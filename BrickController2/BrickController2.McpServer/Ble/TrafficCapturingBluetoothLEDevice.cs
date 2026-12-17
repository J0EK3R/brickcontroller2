// Pass-through wrapper of IBluetoothLEDevice that records all traffic of one GATT device.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Ble;

/// <summary>
/// Forwards every call to the wrapped device unchanged (same results, same exceptions) and records it in the
/// <see cref="BleTrafficBuffer"/> afterwards. The notification callback is wrapped so received data is captured as well.
/// </summary>
public sealed class TrafficCapturingBluetoothLEDevice : IBluetoothLEDevice
{
    private readonly IBluetoothLEDevice _inner;
    private readonly string _address;
    private readonly BleTrafficBuffer _traffic;

    /// <summary>
    /// Creates the wrapper.
    /// </summary>
    /// <param name="inner">The real device.</param>
    /// <param name="address">Address of the device (used to attribute the traffic).</param>
    /// <param name="traffic">Target buffer.</param>
    public TrafficCapturingBluetoothLEDevice(IBluetoothLEDevice inner, string address, BleTrafficBuffer traffic)
    {
        _inner = inner;
        _address = address;
        _traffic = traffic;
    }

    /// <inheritdoc />
    public BluetoothLEDeviceState State => _inner.State;

    /// <inheritdoc />
    public async Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
    {
        // Wrap the callbacks so notifications and remote disconnects are captured without the caller knowing.
        void CharacteristicChanged(Guid characteristic, byte[]? data)
        {
            _traffic.Record(_address, BleDirection.Rx, BleKind.Notify, data, characteristic);
            onCharacteristicChanged(characteristic, data);
        }

        void DeviceDisconnected(IBluetoothLEDevice device)
        {
            _traffic.Record(_address, BleDirection.Rx, BleKind.Disconnect, default);
            // The callback receives the inner device (not this wrapper), exactly as without the decorator;
            // nothing in the app compares device identity, so the wrapper stays invisible to callers.
            onDeviceDisconnected(device);
        }

        try
        {
            var services = await _inner.ConnectAndDiscoverServicesAsync(autoConnect, CharacteristicChanged, DeviceDisconnected, token);
            _traffic.Record(_address, BleDirection.Tx, BleKind.Connect, default, ok: services is not null);
            return services;
        }
        catch (Exception ex)
        {
            _traffic.Record(_address, BleDirection.Tx, BleKind.Connect, default, ok: false, error: ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        try
        {
            await _inner.DisconnectAsync();
            _traffic.Record(_address, BleDirection.Tx, BleKind.Disconnect, default);
        }
        catch (Exception ex)
        {
            _traffic.Record(_address, BleDirection.Tx, BleKind.Disconnect, default, ok: false, error: ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => CaptureBoolAsync(() => _inner.EnableNotificationAsync(characteristic, token), BleKind.Subscribe, characteristic, null);

    /// <inheritdoc />
    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => CaptureBoolAsync(() => _inner.DisableNotificationAsync(characteristic, token), BleKind.Unsubscribe, characteristic, null);

    /// <inheritdoc />
    public async Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token)
    {
        // Read once and null-safe: recording must never throw into the BLE path (callers may pass null).
        var uuid = TryGetUuid(characteristic);
        try
        {
            var data = await _inner.ReadAsync(characteristic, token);
            _traffic.Record(_address, BleDirection.Rx, BleKind.Read, data, uuid, ok: data is not null);
            return data;
        }
        catch (Exception ex)
        {
            _traffic.Record(_address, BleDirection.Rx, BleKind.Read, default, uuid, ok: false, error: ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => CaptureBoolAsync(() => _inner.WriteAsync(characteristic, data, token), BleKind.Write, characteristic, data);

    /// <inheritdoc />
    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => CaptureBoolAsync(() => _inner.WriteNoResponseAsync(characteristic, data, token), BleKind.WriteNoResponse, characteristic, data);

    /// <summary>
    /// Copies the payload, then starts the operation, awaits it and records the result.
    /// </summary>
    private async Task<bool> CaptureBoolAsync(Func<Task<bool>> start, BleKind kind, IGattCharacteristic characteristic, byte[]? data)
    {
        // Snapshot the payload before awaiting: the caller may reuse its buffer while the write is in flight.
        var snapshot = data is null || !_traffic.IsCapturing ? null : (byte[])data.Clone();

        // Read once and null-safe: recording must never throw into the BLE path (callers may pass null).
        var uuid = TryGetUuid(characteristic);
        try
        {
            // The operation starts only now, after the payload was copied: a buffer changed by the write itself cannot win.
            var ok = await start();
            _traffic.Record(_address, BleDirection.Tx, kind, snapshot, uuid, ok: ok);
            return ok;
        }
        catch (Exception ex)
        {
            _traffic.Record(_address, BleDirection.Tx, kind, snapshot, uuid, ok: false, error: ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Returns the UUID of the characteristic, or null if there is no characteristic (a failed connect leaves the
    /// device without one and the inner device then simply returns false) or its UUID cannot be read.
    /// </summary>
    private static Guid? TryGetUuid(IGattCharacteristic? characteristic)
    {
        try
        {
            return characteristic?.Uuid;
        }
        catch (Exception)
        {
            // never let the recording change the behaviour of the BLE call
            return null;
        }
    }
}
