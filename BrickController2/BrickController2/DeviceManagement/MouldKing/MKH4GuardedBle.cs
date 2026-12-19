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
    private volatile MKH4ConnectAttempt? _current;

    /// <summary>
    /// The attempt of the latest connect call, null before the first one.
    /// </summary>
    public MKH4ConnectAttempt? Current => _current;

    /// <summary>
    /// Starts a new attempt and makes it the current one.
    /// </summary>
    public MKH4ConnectAttempt BeginAttempt(CancellationToken callerToken, TimeSpan? deadline, TimeProvider time)
    {
        var attempt = new MKH4ConnectAttempt(callerToken, deadline, time);
        _current = attempt;
        return attempt;
    }

    /// <summary>
    /// True if the attempt is still the latest one. Callbacks of older attempts are never forwarded.
    /// </summary>
    public bool IsCurrent(MKH4ConnectAttempt attempt) => ReferenceEquals(_current, attempt);
}

/// <summary>
/// BLE service that wraps every device it returns, everything else is passed through.
/// </summary>
internal sealed class MKH4GuardedBleService : IBluetoothLEService
{
    private readonly IBluetoothLEService _inner;
    private readonly MKH4LinkGuard _guard;

    public MKH4GuardedBleService(IBluetoothLEService inner, MKH4LinkGuard guard)
    {
        _inner = inner;
        _guard = guard;
    }

    public Task<bool> IsBluetoothLESupportedAsync() => _inner.IsBluetoothLESupportedAsync();

    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => _inner.IsBluetoothLEAdvertisingSupportedAsync();

    public Task<bool> IsBluetoothOnAsync() => _inner.IsBluetoothOnAsync();

    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => _inner.ScanDevicesAsync(scanCallback, token);

    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => _inner.CreateBluetoothLEAdvertiserDevice();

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
    private readonly IBluetoothLEDevice _inner;
    private readonly MKH4LinkGuard _guard;

    public MKH4GuardedBleDevice(IBluetoothLEDevice inner, MKH4LinkGuard guard)
    {
        _inner = inner;
        _guard = guard;
    }

    public BluetoothLEDeviceState State => _inner.State;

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

    public Task DisconnectAsync() => _inner.DisconnectAsync();

    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.EnableNotificationAsync(characteristic, token);

    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.DisableNotificationAsync(characteristic, token);

    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token)
        => _inner.ReadAsync(characteristic, token);

    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => _inner.WriteAsync(characteristic, data, token);

    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => _inner.WriteNoResponseAsync(characteristic, data, token);
}
