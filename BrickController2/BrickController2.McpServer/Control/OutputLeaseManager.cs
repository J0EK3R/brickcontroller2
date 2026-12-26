// Time limited outputs: every value set through MCP is a lease that expires by itself.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control;

/// <summary>
/// A running output lease.
/// </summary>
/// <param name="Channel">Channel number.</param>
/// <param name="Value">The leased value.</param>
/// <param name="Servo">Whether the channel is a servo (expires to the centre, which is value 0).</param>
/// <param name="Deadline">When the lease ends.</param>
public sealed record LeaseInfo(int Channel, float Value, bool Servo, DateTimeOffset Deadline);

/// <summary>
/// Why an output may not start (control switched off, server stopped, connection being released or not owned).
/// </summary>
/// <param name="Code">Stable error code.</param>
/// <param name="Text">Explanation for the client.</param>
public sealed record OutputRefusal(string Code, string Text);

/// <summary>
/// Thrown by <see cref="OutputLeaseManager.Apply"/> when the guard refuses a non-zero value.
/// </summary>
public sealed class OutputRefusedException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="refusal">The reason.</param>
    public OutputRefusedException(OutputRefusal refusal) : base(refusal.Text)
    {
        Refusal = refusal;
    }

    /// <summary>
    /// The reason.
    /// </summary>
    public OutputRefusal Refusal { get; }
}

/// <summary>
/// Thrown by <see cref="OutputLeaseManager.ApplyRun"/> when the lease of the channel is no longer the one the run holds
/// (a stop path dropped it, <c>set_output</c> replaced it, the link is gone). Nothing was written.
/// </summary>
public sealed class LeaseLostException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    public LeaseLostException() : base("The lease of the channel is not held by this run any more.")
    {
    }
}

/// <summary>
/// The lease a sequence run holds. The manager compares it by reference, so a lease of another writer with equal values is
/// never mistaken for it.
/// </summary>
public sealed class RunLeaseToken
{
    internal RunLeaseToken(OutputLeaseManager.Lease lease)
    {
        Lease = lease;
    }

    internal OutputLeaseManager.Lease Lease { get; }

    /// <summary>
    /// The lease values.
    /// </summary>
    public LeaseInfo Info => new(Lease.Channel, Lease.Value, Lease.Servo, Lease.Deadline);
}

/// <summary>
/// A running raw drive hold (the stop telegram is sent when it ends).
/// </summary>
/// <param name="Deadline">When the hold ends.</param>
public sealed record RawHoldInfo(DateTimeOffset Deadline);

/// <summary>
/// Owns the lease table and the 50 ms timer that ends leases. The timer exists only while a lease or hold exists.
/// Everything here runs on the caller's or the timer's thread, never on the UI thread, so a blocked UI cannot delay a
/// stop. Writes of one device are serialised by a per-device lock that is only held for the synchronous
/// <see cref="Device.SetOutput"/> call; lock order is device lock, then table lock.
/// </summary>
public sealed class OutputLeaseManager : IDisposable
{
    /// <summary>
    /// Smallest lease duration in milliseconds.
    /// </summary>
    public const int MinTtlMs = 100;

    /// <summary>
    /// Largest lease duration in milliseconds.
    /// </summary>
    public const int MaxTtlMs = 10_000;

    /// <summary>
    /// Default lease duration in milliseconds.
    /// </summary>
    public const int DefaultTtlMs = 1000;

    /// <summary>
    /// How often a failing expiry write is retried before the device is disconnected.
    /// </summary>
    public const int MaxExpiryRetries = 3;

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// One lease of the table (internal only so <see cref="RunLeaseToken"/> can hold it).
    /// </summary>
    internal sealed class Lease(Device device, int channel, float value, bool servo, DateTimeOffset deadline)
    {
        public Device Device { get; } = device;
        public int Channel { get; } = channel;
        public float Value { get; } = value;
        public bool Servo { get; } = servo;
        public DateTimeOffset Deadline { get; } = deadline;
        public int Failures { get; set; }
    }

    private sealed class RawHold(Device device, DateTimeOffset deadline, Action<string> stop)
    {
        public Device Device { get; } = device;
        public DateTimeOffset Deadline { get; } = deadline;
        public Action<string> Stop { get; } = stop;
    }

    private readonly TimeProvider _time;
    private readonly OutputTracker _outputs;
    private readonly ControlAudit _audit;
    private readonly object _table = new();
    private readonly object _timerLock = new();
    private readonly Dictionary<(string Device, int Channel), Lease> _leases = [];
    private readonly Dictionary<string, RawHold> _holds = [];
    private readonly ConcurrentDictionary<string, object> _deviceLocks = new();
    // Last value written per channel and time of the last REAL value change per device (see RemainingZeroHold).
    private readonly ConcurrentDictionary<(string Device, int Channel), float> _lastValues = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastChange = new();
    private readonly KeyedRateLimit _setRate;
    private ITimer? _timer;
    private int _ticking;
    private int _stopDepth;
    private long _stopGeneration;
    private bool _disposed;

    /// <summary>
    /// Creates the manager.
    /// </summary>
    /// <param name="time">Clock (a fake clock in tests).</param>
    /// <param name="outputs">Remembers the values set through MCP.</param>
    /// <param name="audit">Audit trace.</param>
    public OutputLeaseManager(TimeProvider time, OutputTracker outputs, ControlAudit audit)
    {
        _time = time;
        _outputs = outputs;
        _audit = audit;
        _setRate = new KeyedRateLimit(() => new TokenBucket(time, 20, 20));
    }

    /// <summary>
    /// Checked under the device lock before a non-zero value is written. Stop paths first change the state the guard reads
    /// and then take the same lock to zero the device, so no output can start after a stop has zeroed the device.
    /// </summary>
    public Func<Device, OutputRefusal?>? Guard { get; set; }

    /// <summary>
    /// Raised (on the timer thread) when ending a lease failed repeatedly; the owner should disconnect the device.
    /// </summary>
    public event Action<Device>? ExpiryFailed;

    /// <summary>
    /// True while an emergency stop is running (see <see cref="BeginStop"/>).
    /// </summary>
    public bool IsStopping => Volatile.Read(ref _stopDepth) > 0;

    /// <summary>
    /// The refusal every non-zero output, raw drive and raw advertisement gets while an emergency stop runs.
    /// </summary>
    public static OutputRefusal StoppingRefusal { get; } = new(
        ControlErrors.DeviceBusy, "An emergency stop is running; nothing was written, retry in a moment.");

    /// <summary>
    /// Opens the stop gate: until the returned scope is disposed every non-zero value of <see cref="Apply"/> and
    /// <see cref="ApplyRun"/> is refused. The gate is closed BEFORE the stop looks at any device, and a writer checks it under
    /// the device lock that also covers its lease insert. A writer therefore either saw the gate open and finished (lease in
    /// the table) before the stop zeroes that device, or sees it closed and writes nothing. Nested and concurrent stops count.
    /// </summary>
    /// <returns>The scope; dispose it when the stop is complete.</returns>
    public IDisposable BeginStop()
    {
        Interlocked.Increment(ref _stopDepth);
        Interlocked.Increment(ref _stopGeneration);
        return new StopScope(this);
    }

    /// <summary>
    /// Counts the beginnings AND the ends of emergency stops. A request reads it before it checks anything and hands it to
    /// <see cref="Apply"/> / <see cref="ApplyRun"/> (or the session's raw / advertise checks); when a stop began or ended in
    /// between, the request is refused, so a request that passed its checks before a stop can never start an output after it.
    /// </summary>
    public long StopGeneration => Interlocked.Read(ref _stopGeneration);

    // Closes the gate once, however often it is disposed.
    private sealed class StopScope(OutputLeaseManager owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                // Generation first: a request that read it while the gate was shut must not pass after the gate opens.
                Interlocked.Increment(ref owner._stopGeneration);
                Interlocked.Decrement(ref owner._stopDepth);
            }
        }
    }

    /// <summary>
    /// Takes one token of the per-device <c>set_output</c> rate limit (20 calls per second, burst 20).
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <param name="retryAfterMs">When refused: milliseconds to wait.</param>
    public bool TryAcquireSetRate(string deviceId, out int retryAfterMs) => _setRate.TryTake(deviceId, 1, out retryAfterMs);

    /// <summary>
    /// Sets one channel. A non-zero value starts (or replaces) a lease; zero stops the channel and drops the lease.
    /// A failing <see cref="Device.SetOutput"/> leaves the lease table unchanged and the exception propagates.
    /// </summary>
    /// <param name="device">The connected device.</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="value">Value -1..1.</param>
    /// <param name="servo">Whether the channel is a servo.</param>
    /// <param name="ttlMs">Lease duration (ignored for zero).</param>
    /// <param name="generation"><see cref="StopGeneration"/> read when the request began (null = not tracked); a changed value refuses a non-zero value.</param>
    /// <returns>The lease, or null for value 0.</returns>
    public LeaseInfo? Apply(Device device, int channel, float value, bool servo, int ttlMs, long? generation = null)
    {
        LeaseInfo? info = null;
        lock (DeviceLock(device.Id))
        {
            if (value != 0F && CheckStartAllowed(device, generation) is { } refusal)
            {
                throw new OutputRefusedException(refusal);
            }

            device.SetOutput(channel, value);
            Wrote(device.Id, channel, value);
            lock (_table)
            {
                var key = (device.Id, channel);
                var replaced = _leases.ContainsKey(key);
                if (value == 0F)
                {
                    _leases.Remove(key);
                    _audit.Info($"set_output dev={device.Id} ch={channel} value=0 (lease dropped={replaced})");
                }
                else
                {
                    var lease = new Lease(device, channel, value, servo, _time.GetUtcNow().AddMilliseconds(ttlMs));
                    _leases[key] = lease;
                    info = new LeaseInfo(channel, value, servo, lease.Deadline);
                    _audit.Info($"set_output dev={device.Id} ch={channel} value={value:0.###} ttl={ttlMs}ms{(replaced ? " (lease replaced)" : string.Empty)}");
                }
            }
        }

        EnsureTimer();
        return info;
    }

    // Remembers a value that was written to the device. Only a value that differs from the previous one counts as a change and
    // restarts the zero hold clock of the device (a repeated write of the same value is not new information for the hub; a
    // channel never written is assumed to be at zero, like after a connect).
    private void Wrote(string deviceId, int channel, float value)
    {
        _outputs.Set(deviceId, channel, value);
        var previous = _lastValues.TryGetValue((deviceId, channel), out var old) ? old : 0F;
        _lastValues[(deviceId, channel)] = value;
        if (previous != value)
        {
            _lastChange[deviceId] = _time.GetUtcNow();
        }
    }

    /// <summary>
    /// How much longer a connected device must stay connected so that its last output change had <paramref name="minHold"/> to
    /// reach the air. Advertising hubs send a change only with the next round of their output loop, so a link that is closed
    /// right after a zero would take the zero with it. Measured from the last real value change (after a stop: the zero).
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="minHold">Time a change needs to be on air.</param>
    /// <returns>The remaining time, zero for an unknown, idle or not connected device.</returns>
    public TimeSpan RemainingZeroHold(Device device, TimeSpan minHold)
    {
        if (device.DeviceState != DeviceState.Connected || !_lastChange.TryGetValue(device.Id, out var changed))
        {
            return TimeSpan.Zero;
        }

        var remaining = minHold - (_time.GetUtcNow() - changed);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    // The stop gate first, then the owner's guard; both are evaluated under the device lock of the write.
    // A request whose generation is out of date started before a stop and is refused as well.
    private OutputRefusal? CheckStartAllowed(Device device, long? generation)
        => IsStopping || (generation is { } g && g != StopGeneration) ? StoppingRefusal : Guard?.Invoke(device);

    /// <summary>
    /// Writes one value of a sequence run and renews the lease of the channel. Under the device lock: the table lease must be
    /// exactly <paramref name="previous"/> (null = the channel must be free), otherwise nothing is written and
    /// <see cref="LeaseLostException"/> is thrown; then the guard is checked for a non-zero value. The lease is also stored for
    /// value 0, so a run keeps the channel through a zero point (<see cref="Apply"/> would drop it). If the runner dies the
    /// lease expires on its own and writes 0.
    /// </summary>
    /// <param name="device">The connected device.</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="value">Value -1..1.</param>
    /// <param name="servo">Whether the channel is a servo.</param>
    /// <param name="ttlMs">Lease duration.</param>
    /// <param name="previous">The lease the run got from the last call, or null for the first call.</param>
    /// <param name="generation"><see cref="StopGeneration"/> read when the start request began (null = not tracked); only checked for the first call.</param>
    /// <returns>The new lease token.</returns>
    public RunLeaseToken ApplyRun(Device device, int channel, float value, bool servo, int ttlMs, RunLeaseToken? previous, long? generation = null)
    {
        RunLeaseToken token;
        lock (DeviceLock(device.Id))
        {
            lock (_table)
            {
                var held = _leases.GetValueOrDefault((device.Id, channel));
                if (previous is null ? held is not null : !ReferenceEquals(held, previous.Lease))
                {
                    throw new LeaseLostException();
                }
            }

            if (device.DeviceState != DeviceState.Connected)
            {
                throw new LeaseLostException();
            }

            // A NEW run is refused for every value while a stop runs (or began since the request): a run that starts with a zero
            // point stores a lease too, which nothing would drop after the gate reopens. A continuing run needs no check of its
            // own: the stop dropped its lease, so it ends with LeaseLostException.
            if (previous is null && (IsStopping || (generation is { } start && start != StopGeneration)))
            {
                throw new OutputRefusedException(StoppingRefusal);
            }

            if (value != 0F && CheckStartAllowed(device, null) is { } refusal)
            {
                throw new OutputRefusedException(refusal);
            }

            device.SetOutput(channel, value);
            Wrote(device.Id, channel, value);
            var lease = new Lease(device, channel, value, servo, _time.GetUtcNow().AddMilliseconds(ttlMs));
            lock (_table)
            {
                _leases[(device.Id, channel)] = lease;
            }

            token = new RunLeaseToken(lease);
        }

        EnsureTimer();
        return token;
    }

    /// <summary>
    /// Ends a sequence run: writes 0 (a servo returns to its centre) and removes the lease, but only while the lease is still
    /// the one of the run. Under the same device lock as <see cref="ZeroDevice(Device)"/>, so no late write of the runner can
    /// follow. When the write throws the lease stays in the table on purpose: its expiry retries and finally disconnects.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="previous">The lease the run holds.</param>
    /// <returns>True when the channel was written and the lease removed; false when the run no longer held the lease (nothing written).</returns>
    public bool StopRun(Device device, int channel, RunLeaseToken previous)
    {
        lock (DeviceLock(device.Id))
        {
            lock (_table)
            {
                if (!ReferenceEquals(_leases.GetValueOrDefault((device.Id, channel)), previous.Lease))
                {
                    return false;
                }
            }

            if (device.DeviceState == DeviceState.Connected)
            {
                device.SetOutput(channel, 0F);
                Wrote(device.Id, channel, 0F);
            }

            RemoveLease((device.Id, channel), previous.Lease);
            return true;
        }
    }

    /// <summary>
    /// Zeroes every channel of a connected device and drops its leases, atomically with respect to <see cref="Apply"/>.
    /// Each channel is written in its own try/catch.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <returns>The channels that were written.</returns>
    public List<int> ZeroDevice(Device device) => ZeroDevice(device, out _);

    /// <summary>
    /// Like <see cref="ZeroDevice(Device)"/>; also tells whether a raw hold was dropped. That answer is taken atomically with
    /// the drop, so a hold that a concurrent raw drive armed up to that moment is never missed by the caller's stop.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="droppedHold">Whether a raw hold existed and was dropped.</param>
    /// <returns>The channels that were written.</returns>
    public List<int> ZeroDevice(Device device, out bool droppedHold)
    {
        var stopped = new List<int>();
        lock (DeviceLock(device.Id))
        {
            if (device.DeviceState == DeviceState.Connected)
            {
                for (var channel = 0; channel < device.NumberOfChannels; channel++)
                {
                    try
                    {
                        device.SetOutput(channel, 0F);
                        Wrote(device.Id, channel, 0F);
                        stopped.Add(channel);
                    }
                    catch (Exception ex)
                    {
                        _audit.Error($"zero failed dev={device.Id} ch={channel}: {ex.Message}");
                    }
                }
            }

            DropDevice(device.Id, "zeroed", out droppedHold);
        }

        return stopped;
    }

    /// <summary>
    /// The running leases of a device.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    public IReadOnlyList<LeaseInfo> GetLeases(string deviceId)
    {
        lock (_table)
        {
            return _leases.Where(l => l.Key.Device == deviceId).OrderBy(l => l.Key.Channel)
                .Select(l => new LeaseInfo(l.Value.Channel, l.Value.Value, l.Value.Servo, l.Value.Deadline)).ToList();
        }
    }

    /// <summary>
    /// The devices that have at least one running lease, whatever the connection registry says. Used by the emergency stop
    /// as a safety net, so a lease can never be dropped without a zero write to its device.
    /// </summary>
    public IReadOnlyList<Device> LeaseDevices()
    {
        lock (_table)
        {
            return _leases.Values.Select(l => l.Device).DistinctBy(d => d.Id).ToList();
        }
    }

    /// <summary>
    /// Number of running leases (all devices).
    /// </summary>
    public int LeaseCount
    {
        get { lock (_table) { return _leases.Count; } }
    }

    /// <summary>
    /// Number of running raw holds.
    /// </summary>
    public int HoldCount
    {
        get { lock (_table) { return _holds.Count; } }
    }

    /// <summary>
    /// Arms (or replaces) the raw drive hold of a device. When it ends, <paramref name="stop"/> is called on the timer thread; it must start the stop and return at once.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="holdMs">Hold duration.</param>
    /// <param name="stop">Sends the stop telegram; the argument is the reason.</param>
    public RawHoldInfo ArmRawHold(Device device, int holdMs, Action<string> stop)
    {
        var hold = new RawHold(device, _time.GetUtcNow().AddMilliseconds(holdMs), stop);
        lock (_table)
        {
            _holds[device.Id] = hold;
        }

        EnsureTimer();
        return new RawHoldInfo(hold.Deadline);
    }

    /// <summary>
    /// The raw hold of a device, or null.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    public RawHoldInfo? GetRawHold(string deviceId)
    {
        lock (_table)
        {
            return _holds.TryGetValue(deviceId, out var hold) ? new RawHoldInfo(hold.Deadline) : null;
        }
    }

    /// <summary>
    /// Ids of the devices that have a raw hold.
    /// </summary>
    public IReadOnlyList<(Device Device, Action<string> Stop)> RawHolds()
    {
        lock (_table)
        {
            return _holds.Values.Select(h => (h.Device, h.Stop)).ToList();
        }
    }

    /// <summary>
    /// Forgets the raw hold of a device without sending anything.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    public bool DropRawHold(string deviceId)
    {
        lock (_table)
        {
            return _holds.Remove(deviceId);
        }
    }

    /// <summary>
    /// Drops all leases and the raw hold of a device without writing anything (used when the link is gone).
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <param name="reason">Reason for the audit line.</param>
    /// <returns>The number of dropped leases.</returns>
    public int DropDevice(string deviceId, string reason) => DropDevice(deviceId, reason, out _);

    /// <summary>
    /// Like <see cref="DropDevice(string,string)"/>; also tells whether a raw hold was dropped.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <param name="reason">Reason for the audit line.</param>
    /// <param name="droppedHold">Whether a raw hold existed and was dropped.</param>
    /// <returns>The number of dropped leases.</returns>
    public int DropDevice(string deviceId, string reason, out bool droppedHold)
    {
        int count;
        lock (_table)
        {
            var keys = _leases.Keys.Where(k => k.Device == deviceId).ToList();
            keys.ForEach(k => _leases.Remove(k));
            droppedHold = _holds.Remove(deviceId);
            count = keys.Count;
        }

        if (count > 0)
        {
            _audit.Info($"lease cancelled dev={deviceId} count={count} reason={reason}");
        }

        return count;
    }

    /// <summary>
    /// Drops every lease and raw hold without writing anything (the caller zeroes the devices).
    /// </summary>
    /// <returns>The number of dropped leases.</returns>
    public int DropAll() => DropAll(out _);

    /// <summary>
    /// Like <see cref="DropAll()"/>; also returns the devices whose raw hold was dropped.
    /// </summary>
    /// <param name="holdDevices">The devices that had a raw hold.</param>
    /// <returns>The number of dropped leases.</returns>
    public int DropAll(out IReadOnlyList<Device> holdDevices) => DropAll(out holdDevices, out _);

    /// <summary>
    /// Like <see cref="DropAll()"/>; also returns the devices whose raw hold was dropped and the devices that still had a lease.
    /// The caller must zero the latter AFTER this call, so a lease can never be dropped without a zero write.
    /// </summary>
    /// <param name="holdDevices">The devices that had a raw hold.</param>
    /// <param name="leaseDevices">The devices of the dropped leases.</param>
    /// <returns>The number of dropped leases.</returns>
    public int DropAll(out IReadOnlyList<Device> holdDevices, out IReadOnlyList<Device> leaseDevices)
    {
        lock (_table)
        {
            var count = _leases.Count;
            holdDevices = _holds.Values.Select(h => h.Device).ToList();
            leaseDevices = _leases.Values.Select(l => l.Device).DistinctBy(d => d.Id).ToList();
            _leases.Clear();
            _holds.Clear();
            return count;
        }
    }

    /// <summary>
    /// Ends leases and holds whose deadline has passed. Called by the timer; public so tests can drive it with a fake clock.
    /// </summary>
    public void Tick()
    {
        // Overlapping ticks (slow expiry write) are skipped instead of queueing up.
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            var now = _time.GetUtcNow();
            foreach (var lease in DueLeases(now))
            {
                ExpireLease(lease);
            }

            foreach (var hold in DueHolds(now))
            {
                ExpireHold(hold);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
            DisposeTimerWhenIdle();
        }
    }

    private List<Lease> DueLeases(DateTimeOffset now)
    {
        lock (_table)
        {
            return _leases.Values.Where(l => l.Deadline <= now).ToList();
        }
    }

    private List<RawHold> DueHolds(DateTimeOffset now)
    {
        lock (_table)
        {
            return _holds.Values.Where(h => h.Deadline <= now).ToList();
        }
    }

    // Writes 0 to the channel of an expired lease; failures are retried on the next ticks.
    private void ExpireLease(Lease lease)
    {
        var failed = false;
        lock (DeviceLock(lease.Device.Id))
        {
            var key = (lease.Device.Id, lease.Channel);
            lock (_table)
            {
                // Replaced or dropped in the meantime: nothing to do.
                if (!_leases.TryGetValue(key, out var current) || !ReferenceEquals(current, lease))
                {
                    return;
                }
            }

            if (lease.Device.DeviceState != DeviceState.Connected)
            {
                // The link is gone: nothing to write (a lost link ends the session; no output is written to it).
                RemoveLease(key, lease);
                return;
            }

            try
            {
                lease.Device.SetOutput(lease.Channel, 0F);
                Wrote(lease.Device.Id, lease.Channel, 0F);
                RemoveLease(key, lease);
                _audit.Info($"lease expired dev={lease.Device.Id} ch={lease.Channel}{(lease.Servo ? " (servo to centre)" : string.Empty)}");
            }
            catch (Exception ex)
            {
                lease.Failures++;
                if (lease.Failures > MaxExpiryRetries)
                {
                    RemoveLease(key, lease);
                    _audit.Error($"lease expiry write failed dev={lease.Device.Id} ch={lease.Channel}, disconnecting: {ex.Message}");
                    failed = true;
                }
            }
        }

        if (failed)
        {
            RaiseExpiryFailed(lease.Device);
        }
    }

    private void RemoveLease((string Device, int Channel) key, Lease lease)
    {
        lock (_table)
        {
            if (_leases.TryGetValue(key, out var current) && ReferenceEquals(current, lease))
            {
                _leases.Remove(key);
            }
        }
    }

    // Starts the stop telegram (the callback only registers and starts it, it never blocks the timer) and then removes the
    // hold: whoever finds no hold afterwards finds the registered stop instead and can wait for it.
    private void ExpireHold(RawHold hold)
    {
        lock (_table)
        {
            if (!_holds.TryGetValue(hold.Device.Id, out var current) || !ReferenceEquals(current, hold))
            {
                return;
            }
        }

        try
        {
            hold.Stop("hold expired");
        }
        catch (Exception ex)
        {
            _audit.Error($"raw stop failed dev={hold.Device.Id}: {ex.Message}");
        }

        lock (_table)
        {
            if (_holds.TryGetValue(hold.Device.Id, out var current) && ReferenceEquals(current, hold))
            {
                _holds.Remove(hold.Device.Id);
            }
        }
    }

    private void RaiseExpiryFailed(Device device)
    {
        try
        {
            ExpiryFailed?.Invoke(device);
        }
        catch (Exception ex)
        {
            _audit.Error($"expiry failure handler threw: {ex.Message}");
        }
    }

    private object DeviceLock(string deviceId) => _deviceLocks.GetOrAdd(deviceId, _ => new object());

    // Creates the timer when the first lease or hold exists.
    private void EnsureTimer()
    {
        lock (_timerLock)
        {
            if (_timer is null && !_disposed)
            {
                _timer = _time.CreateTimer(_ => Tick(), null, TickInterval, TickInterval);
            }
        }
    }

    // Disposes the timer with the last lease; re-checked under the timer lock so a concurrent Apply cannot be left without timer.
    private void DisposeTimerWhenIdle()
    {
        lock (_timerLock)
        {
            if (_timer is not null && LeaseCount == 0 && HoldCount == 0)
            {
                _timer.Dispose();
                _timer = null;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_timerLock)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
