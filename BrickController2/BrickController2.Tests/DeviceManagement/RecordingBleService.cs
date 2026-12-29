using BrickController2.PlatformServices.BluetoothLE;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Tests.DeviceManagement;

/// <summary>
/// Minimal in-memory Bluetooth LE stack for device tests: it offers one known device with the given GATT services
/// and records every write sent to it.
/// </summary>
internal sealed class RecordingBleService : IBluetoothLEService
{
    private readonly RecordingBleDevice _device;

    public RecordingBleService(IEnumerable<IGattService> services)
    {
        _device = new RecordingBleDevice(services);
    }

    /// <summary>
    /// The device handed out for every address.
    /// </summary>
    public RecordingBleDevice Device => _device;

    public Task<bool> IsBluetoothLESupportedAsync() => Task.FromResult(true);
    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Task.FromResult(false);
    public Task<bool> IsBluetoothOnAsync() => Task.FromResult(true);
    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => Task.FromResult(true);
    public Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address) => Task.FromResult<IBluetoothLEDevice?>(_device);
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => null;
}

/// <summary>
/// A GATT service made of the given characteristic UUIDs.
/// </summary>
internal sealed record FakeGattService(Guid Uuid, IEnumerable<IGattCharacteristic> Characteristics) : IGattService
{
    public FakeGattService(string uuid, params string[] characteristicUuids)
        : this(Guid.Parse(uuid), characteristicUuids.Select(c => (IGattCharacteristic)new FakeGattCharacteristic(Guid.Parse(c))).ToArray())
    {
    }
}

/// <summary>
/// A GATT characteristic identified by its UUID only.
/// </summary>
internal sealed record FakeGattCharacteristic(Guid Uuid) : IGattCharacteristic;

/// <summary>
/// A write that reached the device.
/// </summary>
internal sealed record RecordedWrite(Guid Characteristic, byte[] Data);

/// <summary>
/// A connectable device that accepts everything and records the writes. Waiting for a write is event driven, it never polls.
/// </summary>
internal sealed class RecordingBleDevice : IBluetoothLEDevice
{
    // Upper bound for a wait, it only keeps a broken test from hanging, it is never part of a passing run.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private readonly IEnumerable<IGattService> _services;
    private readonly object _lock = new();
    private readonly List<RecordedWrite> _writes = [];
    private readonly List<(Func<RecordedWrite, bool> Match, TaskCompletionSource<RecordedWrite> Source)> _waiters = [];

    public RecordingBleDevice(IEnumerable<IGattService> services)
    {
        _services = services;
    }

    public BluetoothLEDeviceState State => BluetoothLEDeviceState.Connected;

    /// <summary>
    /// Snapshot of all writes in the order they arrived.
    /// </summary>
    public IReadOnlyList<RecordedWrite> Writes
    {
        get
        {
            lock (_lock)
            {
                return [.. _writes];
            }
        }
    }

    /// <summary>
    /// Completes with the first write (already recorded or still to come) that matches the predicate.
    /// Only writes from the given index on are considered, earlier ones are skipped.
    /// </summary>
    public async Task<RecordedWrite> WaitForWriteAsync(Func<RecordedWrite, bool> match, int fromIndex = 0)
    {
        TaskCompletionSource<RecordedWrite> source;
        lock (_lock)
        {
            var existing = _writes.Skip(fromIndex).FirstOrDefault(match);
            if (existing is not null)
            {
                return existing;
            }

            source = new TaskCompletionSource<RecordedWrite>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, source));
        }

        return await source.Task.WaitAsync(WaitLimit);
    }

    public Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
        => Task.FromResult<IEnumerable<IGattService>?>(_services);

    public Task DisconnectAsync() => Task.CompletedTask;
    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);
    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);
    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult<byte[]?>(null);
    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token) => Record(characteristic, data);
    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token) => Record(characteristic, data);

    /// <summary>
    /// Stores a copy of the write (the devices reuse their buffers) and wakes the waiters it satisfies.
    /// </summary>
    private Task<bool> Record(IGattCharacteristic characteristic, byte[] data)
    {
        var write = new RecordedWrite(characteristic.Uuid, (byte[])data.Clone());
        lock (_lock)
        {
            _writes.Add(write);
            foreach (var waiter in _waiters.Where(w => w.Match(write)).ToList())
            {
                _waiters.Remove(waiter);
                waiter.Source.TrySetResult(write);
            }
        }

        return Task.FromResult(true);
    }
}
