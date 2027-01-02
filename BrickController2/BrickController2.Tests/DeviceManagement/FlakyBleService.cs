using BrickController2.PlatformServices.BluetoothLE;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Tests.DeviceManagement;

/// <summary>
/// Minimal in-memory Bluetooth LE stack for device tests whose writes can be made to fail on demand.
/// It offers one known device with the given GATT services.
/// </summary>
internal sealed class FlakyBleService : IBluetoothLEService
{
    public FlakyBleService(IEnumerable<IGattService> services)
    {
        Device = new FlakyBleDevice(services);
    }

    /// <summary>
    /// The device handed out for every address.
    /// </summary>
    public FlakyBleDevice Device { get; }

    public Task<bool> IsBluetoothLESupportedAsync() => Task.FromResult(true);
    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Task.FromResult(false);
    public Task<bool> IsBluetoothOnAsync() => Task.FromResult(true);
    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => Task.FromResult(true);
    public Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address) => Task.FromResult<IBluetoothLEDevice?>(Device);
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => null;
}

/// <summary>
/// A GATT service made of the given characteristic UUIDs.
/// </summary>
internal sealed record FlakyGattService(Guid Uuid, IEnumerable<IGattCharacteristic> Characteristics) : IGattService
{
    public FlakyGattService(string uuid, params string[] characteristicUuids)
        : this(Guid.Parse(uuid), characteristicUuids.Select(c => (IGattCharacteristic)new FlakyGattCharacteristic(Guid.Parse(c))).ToArray())
    {
    }
}

/// <summary>
/// A GATT characteristic identified by its UUID only.
/// </summary>
internal sealed record FlakyGattCharacteristic(Guid Uuid) : IGattCharacteristic;

/// <summary>
/// A connectable device that records every write attempt. While <see cref="FailWrites"/> is set, writes return false
/// at once (the link stays up), otherwise they succeed. Waiting is event driven, it never polls.
/// </summary>
internal sealed class FlakyBleDevice : IBluetoothLEDevice
{
    // Upper bound for a wait that is expected to succeed, it only keeps a broken test from hanging.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private readonly IEnumerable<IGattService> _services;
    private readonly object _lock = new();
    private Action<Guid, byte[]?>? _onCharacteristicChanged;
    private readonly List<byte[]> _writes = [];
    private readonly List<long> _failedAttemptTimestamps = [];
    private readonly List<(Func<byte[], bool> Match, int FromIndex, TaskCompletionSource Source)> _writeWaiters = [];
    private readonly List<(int Count, TaskCompletionSource Source)> _failureWaiters = [];

    public FlakyBleDevice(IEnumerable<IGattService> services)
    {
        _services = services;
    }

    /// <summary>
    /// When true every write fails.
    /// </summary>
    public volatile bool FailWrites;

    /// <summary>
    /// Notifications delivered to the device when it enables notifications, like a hub announcing its attached peripherals.
    /// </summary>
    public List<byte[]> NotificationsOnEnable { get; } = [];

    public BluetoothLEDeviceState State => BluetoothLEDeviceState.Connected;

    /// <summary>
    /// Snapshot of all successful writes in the order they arrived.
    /// </summary>
    public IReadOnlyList<byte[]> Writes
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
    /// Number of writes that failed so far.
    /// </summary>
    public int FailedAttempts
    {
        get
        {
            lock (_lock)
            {
                return _failedAttemptTimestamps.Count;
            }
        }
    }

    /// <summary>
    /// Time between two failed attempts, counted by their ordinal numbers (the first attempt has number 1).
    /// </summary>
    public TimeSpan TimeBetweenFailedAttempts(int first, int last)
    {
        lock (_lock)
        {
            return Stopwatch.GetElapsedTime(_failedAttemptTimestamps[first - 1], _failedAttemptTimestamps[last - 1]);
        }
    }

    /// <summary>
    /// Completes when a successful write (already recorded at or after <paramref name="fromIndex"/>, or still to come) matches.
    /// </summary>
    public Task WaitForWriteAsync(Func<byte[], bool> match, int fromIndex = 0, TimeSpan? limit = null)
    {
        TaskCompletionSource source;
        lock (_lock)
        {
            if (_writes.Skip(fromIndex).Any(match))
            {
                return Task.CompletedTask;
            }

            source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _writeWaiters.Add((match, fromIndex, source));
        }

        return source.Task.WaitAsync(limit ?? WaitLimit);
    }

    /// <summary>
    /// Completes when the given number of writes have failed in total.
    /// </summary>
    public Task WaitForFailedAttemptsAsync(int count)
    {
        TaskCompletionSource source;
        lock (_lock)
        {
            if (_failedAttemptTimestamps.Count >= count)
            {
                return Task.CompletedTask;
            }

            source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _failureWaiters.Add((count, source));
        }

        return source.Task.WaitAsync(WaitLimit);
    }

    public Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
    {
        _onCharacteristicChanged = onCharacteristicChanged;
        return Task.FromResult<IEnumerable<IGattService>?>(_services);
    }

    public Task DisconnectAsync() => Task.CompletedTask;
    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
    {
        foreach (var notification in NotificationsOnEnable)
        {
            _onCharacteristicChanged?.Invoke(characteristic.Uuid, notification);
        }

        return Task.FromResult(true);
    }
    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);
    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult<byte[]?>(null);
    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token) => Record(data);
    public Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token) => Record(data);

    /// <summary>
    /// Stores a copy of the write (the devices reuse their buffers) or counts it as failed, and wakes the waiters it satisfies.
    /// </summary>
    private Task<bool> Record(byte[] data)
    {
        lock (_lock)
        {
            if (FailWrites)
            {
                _failedAttemptTimestamps.Add(Stopwatch.GetTimestamp());
                CompleteWaiters(_failureWaiters, w => _failedAttemptTimestamps.Count >= w.Count, w => w.Source);
                return Task.FromResult(false);
            }

            _writes.Add((byte[])data.Clone());
            CompleteWaiters(_writeWaiters, w => _writes.Skip(w.FromIndex).Any(w.Match), w => w.Source);
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Completes and removes all waiters whose condition is met.
    /// </summary>
    private static void CompleteWaiters<T>(List<T> waiters, Func<T, bool> isMet, Func<T, TaskCompletionSource> source)
    {
        foreach (var waiter in waiters.Where(isMet).ToList())
        {
            waiters.Remove(waiter);
            source(waiter).TrySetResult();
        }
    }
}
