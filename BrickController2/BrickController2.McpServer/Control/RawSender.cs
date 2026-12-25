// Sends validated raw telegrams and the profile's stop telegram through the gated BLE wrapper.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Raw;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Writes raw telegrams of a device through the same wrapper path the device itself uses (so the capture below the
/// wrapper records them). The stop telegram has a short wait (500 ms) and falls back to zeroing the channels directly.
/// </summary>
public sealed class RawSender
{
    /// <summary>
    /// How long a raw send waits for the device's own message to finish.
    /// </summary>
    public static readonly TimeSpan BusyTimeout = TimeSpan.FromMilliseconds(1000);

    private static readonly TimeSpan StopTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ResendLockWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StopRetryDelay = TimeSpan.FromMilliseconds(200);
    private const int StopAttempts = 3;

    private readonly ConnectionRegistry _registry;
    private readonly ControlAudit _audit;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Task, byte>> _stops = new();

    /// <summary>
    /// Creates the sender.
    /// </summary>
    /// <param name="registry">Finds the wrapper of a connection.</param>
    /// <param name="audit">Audit trace.</param>
    /// <param name="time">Clock for the retry pauses and lock waits.</param>
    public RawSender(ConnectionRegistry registry, ControlAudit audit, TimeProvider time)
    {
        _registry = registry;
        _audit = audit;
        _time = time;
    }

    /// <summary>
    /// Raised when the stop telegram could not be written after all retries; the owner should disconnect the device.
    /// </summary>
    public event Action<Device>? StopFailed;

    /// <summary>
    /// Zeroes a device when the raw stop telegram could not be written (set by the control session: it goes through the lease
    /// manager, so it takes the device lock and keeps tracker and leases true). Without it the channels are written directly.
    /// </summary>
    public Action<Device>? ZeroFallback { get; set; }

    /// <summary>
    /// Takes the per-device raw lock. A raw drive (check, hold, write) and a raw stop never run at the same time, so a stop
    /// that sees the hold is always written after the drive it belongs to.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="wait">Longest wait.</param>
    /// <param name="token">Cancellation.</param>
    /// <returns>The lock handle, or null when the lock was not free in time.</returns>
    public async Task<IDisposable?> TryLockAsync(Device device, TimeSpan wait, CancellationToken token)
    {
        var semaphore = _locks.GetOrAdd(device.Id, _ => new SemaphoreSlim(1, 1));
        try
        {
            using var limit = new CancellationTokenSource(wait, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
            await semaphore.WaitAsync(linked.Token);
            return new Releaser(semaphore);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a raw operation (a drive or a stop) currently holds the raw lock of the device.
    /// </summary>
    /// <param name="device">The device.</param>
    public bool IsBusy(Device device) => _locks.TryGetValue(device.Id, out var semaphore) && semaphore.CurrentCount == 0;

    /// <summary>
    /// Waits (bounded) until every raw stop that was started for the device has finished.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="timeout">Longest wait.</param>
    public async Task WaitForStopsAsync(Device device, TimeSpan timeout)
    {
        if (!_stops.TryGetValue(device.Id, out var running) || running.IsEmpty)
        {
            return;
        }

        try
        {
            await Task.WhenAll(running.Keys).WaitAsync(timeout, _time);
        }
        catch (Exception)
        {
            // bounded wait: the caller goes on (and disconnects) anyway
        }
    }

    // Releases the lock once, however often it is disposed.
    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }

    /// <summary>
    /// The wrapper of a device's live connection, or null.
    /// </summary>
    /// <param name="device">The device.</param>
    public GatedBluetoothLEDevice? WrapperOf(Device device) => _registry.Get(device.Id)?.Wrapper;

    /// <summary>
    /// Sends validated messages.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="messages">The messages.</param>
    /// <param name="token">Cancellation.</param>
    /// <param name="packetSize">Bytes per BLE write; null = the packet size of the device's profile.</param>
    public Task<RawWriteOutcome> SendAsync(Device device, System.Collections.Generic.IReadOnlyList<RawMessage> messages, CancellationToken token, int? packetSize = null)
    {
        var wrapper = WrapperOf(device);
        return wrapper is null
            ? Task.FromResult(new RawWriteOutcome(RawWriteStatus.NoChannel, 0, 0, "The device has no raw write path."))
            : wrapper.WriteRawAsync(messages.Select(m => m.Bytes).ToList(), BusyTimeout, token, packetSize);
    }

    /// <summary>
    /// Sends the stop telegram. The stop is registered synchronously, so <see cref="WaitForStopsAsync"/> sees every stop
    /// that was started, whoever started it and however many run at once. Never throws.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="reason">Reason for the audit line.</param>
    public Task SendStopAsync(Device device, string reason)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _stops.GetOrAdd(device.Id, _ => new ConcurrentDictionary<Task, byte>());
        running[done.Task] = 0;
        _ = RunStopAsync(device, reason).ContinueWith(
            written =>
            {
                // Unregister first: the failure handler may release the device, which waits for the registered stops.
                running.TryRemove(done.Task, out _);
                done.TrySetResult();
                if (!written.Result)
                {
                    HandleStopFailure(device, reason);
                }
            },
            TaskScheduler.Default);
        return done.Task;
    }

    // Up to three attempts (500 ms wait for the gate each, 200 ms apart). When the raw lock was not free in time the stop is
    // written anyway (a stop is never blocked) and written once more as soon as the lock frees, so that it is the last thing
    // on the wire even if a raw drive was still writing. When the telegram cannot be written at all, every channel is zeroed
    // directly and StopFailed asks the owner to disconnect (the hub has no known failsafe: the motor may keep running).
    private async Task<bool> RunStopAsync(Device device, string reason)
    {
        var wrapper = WrapperOf(device);
        RawWriteOutcome? outcome = null;
        try
        {
            using var held = await TryLockAsync(device, LockWait, CancellationToken.None);
            outcome = await WriteStopAsync(wrapper, StopAttempts);
            if (held is null)
            {
                // A drive still held the lock: its remaining chunks may have been written after our stop.
                using var late = await TryLockAsync(device, ResendLockWait, CancellationToken.None);
                var again = await WriteStopAsync(wrapper, 1);
                outcome = again ?? outcome;
            }
        }
        catch (Exception ex)
        {
            _audit.Error($"raw stop threw dev={device.Id}: {ex.Message}");
        }

        if (outcome?.Status == RawWriteStatus.Ok)
        {
            _audit.Info($"raw stop dev={device.Id} reason={reason}");
            return true;
        }

        return false;
    }

    private void HandleStopFailure(Device device, string reason)
    {
        _audit.Error($"raw stop telegram NOT written dev={device.Id} reason={reason}, zeroing channels and disconnecting");
        ZeroChannels(device);
        try
        {
            StopFailed?.Invoke(device);
        }
        catch (Exception ex)
        {
            _audit.Error($"raw stop failure handler threw: {ex.Message}");
        }
    }

    private async Task<RawWriteOutcome?> WriteStopAsync(GatedBluetoothLEDevice? wrapper, int attempts)
    {
        if (wrapper?.Profile is not { } profile)
        {
            return null;
        }

        RawWriteOutcome? outcome = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            outcome = await wrapper.WriteRawAsync([profile.StopTelegram], StopTimeout, CancellationToken.None);
            if (outcome.Status == RawWriteStatus.Ok || outcome.Status == RawWriteStatus.NoChannel)
            {
                break;
            }

            await Task.Delay(StopRetryDelay, _time);
        }

        return outcome;
    }

    // Fallback: zero every channel, each in its own try/catch. Runs on a pool thread without any lock held, so taking the device
    // lock (held only for one synchronous SetOutput) cannot deadlock or wait unboundedly.
    private void ZeroChannels(Device device)
    {
        if (ZeroFallback is { } fallback)
        {
            try
            {
                fallback(device);
                return;
            }
            catch (Exception ex)
            {
                _audit.Error($"zero fallback failed dev={device.Id}: {ex.Message}");
            }
        }

        for (var channel = 0; channel < device.NumberOfChannels; channel++)
        {
            try
            {
                device.SetOutput(channel, 0F);
            }
            catch (Exception ex)
            {
                _audit.Error($"zero failed dev={device.Id} ch={channel}: {ex.Message}");
            }
        }
    }
}
