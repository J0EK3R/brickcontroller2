// Decorator of the BLE service used by the MKH4.0 module.
//
// It hands the disconnect and notification callbacks of the platform through the current connection attempt
// (MKH4ConnectAttempt) before they reach BluetoothDevice. This gives MKH4 an early, platform independent signal
// for a link loss during the connect setup without touching the base class: the callback is the same on Windows,
// Android and iOS (it is only raised for a connection that was fully established, and the State of the device is
// "Disconnected" from then on).

using BrickController2.PlatformServices.BluetoothLE;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// Holds the attempt that is currently connecting (or is connected).
/// </summary>
internal sealed class MKH4LinkGuard
{
    /// <summary>
    /// The latest attempt. Volatile because the connect task writes it and the platform callback threads read it
    /// without a lock.
    /// </summary>
    private volatile MKH4ConnectAttempt? _current;

    /// <summary>
    /// The attempt of the latest connect call, null before the first one.
    /// </summary>
    public MKH4ConnectAttempt? Current => _current;

    /// <summary>
    /// Starts a new attempt and makes it the current one.
    /// </summary>
    /// <param name="callerToken">Token of the caller (user, page, MCP request).</param>
    /// <param name="deadline">Time limit of the attempt or null for none.</param>
    /// <param name="time">Time source of the deadline.</param>
    /// <returns>The new attempt.</returns>
    public MKH4ConnectAttempt BeginAttempt(CancellationToken callerToken, TimeSpan? deadline, TimeProvider time)
    {
        var attempt = new MKH4ConnectAttempt(callerToken, deadline, time);
        _current = attempt;
        return attempt;
    }

    /// <summary>
    /// True if the attempt is still the latest one. Callbacks of older attempts are never forwarded.
    /// </summary>
    /// <param name="attempt">The attempt to check.</param>
    /// <returns>True if no newer attempt was started.</returns>
    public bool IsCurrent(MKH4ConnectAttempt attempt) => ReferenceEquals(_current, attempt);
}

/// <summary>
/// BLE service that wraps every device it returns, everything else is passed through.
/// </summary>
internal sealed class MKH4GuardedBleService : IBluetoothLEService
{
    /// <summary>
    /// The platform BLE service that does the real work.
    /// </summary>
    private readonly IBluetoothLEService _inner;

    /// <summary>
    /// Provides the current connection attempt to the devices created by this service.
    /// </summary>
    private readonly MKH4LinkGuard _guard;

    /// <summary>
    /// Creates a guarded service together with its own, new link guard (one guard per device).
    /// </summary>
    /// <remarks>
    /// Usable inside a base constructor call: the guard is returned as an out parameter, so that the device
    /// can keep the same instance that the service uses.
    /// </remarks>
    /// <param name="inner">The platform BLE service to wrap.</param>
    /// <param name="guard">The newly created guard that is shared with the returned service.</param>
    /// <returns>The guarded service.</returns>
    internal static MKH4GuardedBleService Create(IBluetoothLEService inner, out MKH4LinkGuard guard)
    {
        guard = new MKH4LinkGuard();
        return new MKH4GuardedBleService(inner, guard);
    }

    /// <summary>
    /// Creates the guarded service.
    /// </summary>
    /// <param name="inner">The platform BLE service to wrap.</param>
    /// <param name="guard">Holder of the current connection attempt.</param>
    public MKH4GuardedBleService(IBluetoothLEService inner, MKH4LinkGuard guard)
    {
        _inner = inner;
        _guard = guard;
    }

    /// <summary>
    /// Passed through to the platform service.
    /// </summary>
    public Task<bool> IsBluetoothLESupportedAsync() => _inner.IsBluetoothLESupportedAsync();

    /// <summary>
    /// Passed through to the platform service.
    /// </summary>
    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => _inner.IsBluetoothLEAdvertisingSupportedAsync();

    /// <summary>
    /// Passed through to the platform service.
    /// </summary>
    public Task<bool> IsBluetoothOnAsync() => _inner.IsBluetoothOnAsync();

    /// <summary>
    /// Passed through to the platform service.
    /// </summary>
    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => _inner.ScanDevicesAsync(scanCallback, token);

    /// <summary>
    /// Passed through to the platform service.
    /// </summary>
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => _inner.CreateBluetoothLEAdvertiserDevice();

    /// <summary>
    /// Returns the platform device wrapped in a <see cref="MKH4GuardedBleDevice"/>, or null if it is unknown.
    /// </summary>
    /// <param name="address">Bluetooth address of the device.</param>
    public async Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
    {
        var device = await _inner.GetKnownDeviceAsync(address).ConfigureAwait(false);
        return device is null ? null : new MKH4GuardedBleDevice(device, _guard);
    }
}

/// <summary>
/// BLE device that routes its callbacks through the attempt that was current when the connect started.
/// </summary>
internal sealed class MKH4GuardedBleDevice : IBluetoothLEDevice
{
    /// <summary>
    /// The platform device that does the real work.
    /// </summary>
    private readonly IBluetoothLEDevice _inner;

    /// <summary>
    /// Provides the connection attempt whose callbacks are guarded.
    /// </summary>
    private readonly MKH4LinkGuard _guard;

    /// <summary>
    /// Creates the guarded device.
    /// </summary>
    /// <param name="inner">The platform device to wrap.</param>
    /// <param name="guard">Holder of the current connection attempt.</param>
    public MKH4GuardedBleDevice(IBluetoothLEDevice inner, MKH4LinkGuard guard)
    {
        _inner = inner;
        _guard = guard;
    }

    /// <summary>
    /// Connection state of the platform device.
    /// </summary>
    public BluetoothLEDeviceState State => _inner.State;

    /// <summary>
    /// Connects the platform device. The notification and disconnect callbacks are routed through the current
    /// attempt, so callbacks of a given-up or outdated attempt never reach the caller.
    /// </summary>
    /// <param name="autoConnect">Passed through to the platform.</param>
    /// <param name="onCharacteristicChanged">Receiver of notifications of an established connection.</param>
    /// <param name="onDeviceDisconnected">Receiver of the disconnect of an established connection.</param>
    /// <param name="token">Cancellation token of the connect call.</param>
    /// <returns>The discovered GATT services, or null if the connect failed.</returns>
    public Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
    {
        var attempt = _guard.Current;
        if (attempt is null)
        {
            return _inner.ConnectAndDiscoverServicesAsync(autoConnect, onCharacteristicChanged, onDeviceDisconnected, token);
        }

        return _inner.ConnectAndDiscoverServicesAsync(
            autoConnect,
            (characteristic, data) =>
            {
                // only the current attempt may feed the device: a late notification of an older attempt (given up
                // or still marked as established after a reconnect started) must not fulfil a request of the new one
                if (!attempt.IsRetired && _guard.IsCurrent(attempt))
                {
                    onCharacteristicChanged(characteristic, data);
                }
            },
            device =>
            {
                // during the setup the loss is only recorded, a retired or outdated attempt is ignored,
                // only the disconnect of the current established connection reaches BluetoothDevice
                if (attempt.OnPlatformDisconnected() && _guard.IsCurrent(attempt))
                {
                    onDeviceDisconnected(device);
                }
            },
            token);
    }

    /// <summary>
    /// Passed through to the platform device.
    /// </summary>
    public Task DisconnectAsync() => _inner.DisconnectAsync();

    /// <summary>
    /// Passed through to the platform device.
    /// </summary>
    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.EnableNotificationAsync(characteristic, token);

    /// <summary>
    /// Passed through to the platform device.
    /// </summary>
    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.DisableNotificationAsync(characteristic, token);

    /// <summary>
    /// Passed through to the platform device.
    /// </summary>
    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.ReadAsync(characteristic, token);

    /// <summary>
    /// Passed through to the platform device.
    /// </summary>
    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => _inner.WriteAsync(characteristic, data, token);

    /// <summary>
    /// Passed through to the platform device.
    /// </summary>
    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => _inner.WriteNoResponseAsync(characteristic, data, token);
}
