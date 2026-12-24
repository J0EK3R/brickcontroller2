// SimulatedGattDevice: a fake GATT peripheral that records every write; used by --simulate and by tests.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Simulation;

/// <summary>
/// One recorded write to a simulated characteristic.
/// </summary>
/// <param name="Characteristic">UUID of the written characteristic.</param>
/// <param name="Data">Bytes written.</param>
/// <param name="WithResponse">True for a confirmed write, false for write-without-response.</param>
/// <param name="Time">UTC time of the write.</param>
public sealed record SimulatedWrite(Guid Characteristic, byte[] Data, bool WithResponse, DateTime Time);

/// <summary>
/// A simulated BLE peripheral. Connecting always succeeds and returns the configured service tree.
/// Reads return configurable values; writes are appended to <see cref="Writes"/>.
/// </summary>
public sealed class SimulatedGattDevice : IBluetoothLEDevice
{
    private const int MaxRecordedWrites = 5000;

    private readonly IReadOnlyList<LinuxGattService> _services;
    private readonly ConcurrentDictionary<Guid, byte[]> _readValues = new();
    private readonly ConcurrentQueue<SimulatedWrite> _writes = new();
    private Action<IBluetoothLEDevice>? _onDisconnected;

    /// <summary>
    /// Creates the simulated peripheral.
    /// </summary>
    /// <param name="address">Device address.</param>
    /// <param name="services">Services returned on connect.</param>
    public SimulatedGattDevice(string address, IReadOnlyList<LinuxGattService> services)
    {
        Address = address;
        _services = services;
    }

    /// <summary>
    /// Device address.
    /// </summary>
    public string Address { get; }

    /// <inheritdoc />
    public BluetoothLEDeviceState State { get; private set; } = BluetoothLEDeviceState.Disconnected;

    /// <summary>
    /// Snapshot of the recorded writes (oldest first, bounded).
    /// </summary>
    public IReadOnlyList<SimulatedWrite> Writes => _writes.ToArray();

    /// <summary>
    /// Sets the value returned by reads of a characteristic.
    /// </summary>
    /// <param name="characteristic">Characteristic UUID.</param>
    /// <param name="value">Value to return.</param>
    public void SetReadValue(Guid characteristic, byte[] value) => _readValues[characteristic] = value;

    /// <summary>
    /// Simulates the peripheral dropping the link.
    /// </summary>
    public void SimulateDisconnect()
    {
        State = BluetoothLEDeviceState.Disconnected;
        _onDisconnected?.Invoke(this);
    }

    /// <inheritdoc />
    public Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
    {
        _onDisconnected = onDeviceDisconnected;
        State = BluetoothLEDeviceState.Connected;
        return Task.FromResult<IEnumerable<IGattService>?>(_services);
    }

    /// <inheritdoc />
    public Task DisconnectAsync()
    {
        State = BluetoothLEDeviceState.Disconnected;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);

    /// <inheritdoc />
    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);

    /// <inheritdoc />
    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token)
        => Task.FromResult<byte[]?>(_readValues.TryGetValue(characteristic.Uuid, out var value) ? value : [0, 0]);

    /// <inheritdoc />
    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => Record(characteristic, data, withResponse: true);

    /// <inheritdoc />
    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
        => Record(characteristic, data, withResponse: false);

    /// <summary>
    /// Appends a write to the bounded log. Writes are also throttled slightly like a real radio link.
    /// </summary>
    private async Task<bool> Record(IGattCharacteristic characteristic, byte[] data, bool withResponse)
    {
        _writes.Enqueue(new SimulatedWrite(characteristic.Uuid, data.ToArray(), withResponse, DateTime.UtcNow));
        while (_writes.Count > MaxRecordedWrites && _writes.TryDequeue(out _))
        {
        }

        await Task.Delay(5).ConfigureAwait(false);
        return true;
    }
}
