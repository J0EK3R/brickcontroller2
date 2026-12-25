// Test runs of sequences on MCP-owned device outputs, built on the output leases.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;

namespace BrickController2.McpServer.Control.Sequences;

/// <summary>
/// Plays a sequence on one channel of a device that MCP owns. It does NOT use the app's <c>SequencePlayer</c>: that one writes
/// straight to the device (no lease, no time limit, no ownership check, errors swallowed) and would bypass every MCP safety net.
/// Instead each 50 ms tick renews an ordinary output lease of 250 ms through <see cref="OutputLeaseManager.ApplyRun"/>. Every
/// other stop path of the control features (<c>stop_all</c>, disconnect, takeover, control switched off, server stop, lost link,
/// <c>set_output</c> on the channel) drops or replaces that lease; the next tick then sees <see cref="LeaseLostException"/> and
/// ends the run without writing anything. If the runner or the process itself dies, the lease expires within 250 ms and the
/// lease manager writes 0 (a servo returns to its centre). The time of a run comes from the clock (elapsed time, not tick
/// counts), so slow ticks cannot stretch it. The timer exists only while runs exist.
/// </summary>
public sealed class SequenceRunner : IDisposable
{
    /// <summary>
    /// Time between two writes.
    /// </summary>
    public const int TickMs = 50;

    /// <summary>
    /// Lease duration of every write: five ticks, so a missed tick does not end the run but a dead runner stops the motor quickly.
    /// </summary>
    public const int LeaseTtlMs = 250;

    /// <summary>
    /// Largest number of simultaneous runs.
    /// </summary>
    public const int MaxRuns = 8;

    /// <summary>
    /// Hard time limit of a run (also for looping sequences).
    /// </summary>
    public const int MaxRunMs = 60_000;

    /// <summary>
    /// Shortest allowed time limit.
    /// </summary>
    public const int MinRunMs = 100;

    /// <summary>
    /// Default time limit of a looping sequence.
    /// </summary>
    public const int DefaultLoopMs = 10_000;

    private const int KeptFinished = 20;

    private readonly TimeProvider _time;
    private readonly OutputLeaseManager _leases;
    private readonly ControlSession _session;
    private readonly ControlAudit _audit;
    private readonly object _lock = new();
    private readonly List<SequenceRun> _active = [];
    private readonly List<SequenceRun> _finished = [];
    private ITimer? _timer;
    private int _ticking;
    private int _nextId;
    private bool _disposed;

    /// <summary>
    /// Creates the runner.
    /// </summary>
    /// <param name="time">Clock (a fake clock in tests).</param>
    /// <param name="leases">The lease table the runs write through.</param>
    /// <param name="session">Control session (policy and ownership checks to classify the end of a run).</param>
    /// <param name="audit">Audit trace.</param>
    public SequenceRunner(TimeProvider time, OutputLeaseManager leases, ControlSession session, ControlAudit audit)
    {
        _time = time;
        _leases = leases;
        _session = session;
        _audit = audit;
    }

    /// <summary>
    /// The runs that are active now.
    /// </summary>
    public IReadOnlyList<SequenceRun> ActiveRuns()
    {
        lock (_lock)
        {
            return _active.ToList();
        }
    }

    /// <summary>
    /// The last finished runs, newest first.
    /// </summary>
    public IReadOnlyList<SequenceRun> FinishedRuns()
    {
        lock (_lock)
        {
            return _finished.AsEnumerable().Reverse().ToList();
        }
    }

    /// <summary>
    /// Whether a run of this sequence is active.
    /// </summary>
    /// <param name="sequence">The sequence.</param>
    public bool IsRunningFor(Sequence sequence)
    {
        lock (_lock)
        {
            return _active.Any(r => r.SequenceId == sequence.Id);
        }
    }

    /// <summary>
    /// Whether a run is active on the channel.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <param name="channel">Channel number.</param>
    public bool IsRunning(string deviceId, int channel)
    {
        lock (_lock)
        {
            return _active.Any(r => r.Device.Id == deviceId && r.Channel == channel);
        }
    }

    /// <summary>
    /// Starts a run and writes its first value at once. The caller has checked control, ownership, calibration and the channel
    /// range. Nothing is registered when the first write fails.
    /// </summary>
    /// <param name="sequence">The sequence (copied).</param>
    /// <param name="device">A connected, MCP-owned device.</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="servo">Whether the channel is a servo.</param>
    /// <param name="invert">Negate the values.</param>
    /// <param name="maxMs">Time limit (<see cref="MinRunMs"/>..<see cref="MaxRunMs"/>).</param>
    /// <param name="generation">Stop generation read when the request began; an emergency stop since then refuses the start.</param>
    public SequenceRun Start(Sequence sequence, Device device, int channel, bool servo, bool invert, int maxMs, long? generation = null)
    {
        var points = sequence.ControlPoints.Select(p => (p.Value, p.DurationMs)).ToList();
        SequenceRun run;
        lock (_lock)
        {
            if (_disposed)
            {
                throw ControlErrors.Make(ControlErrors.Cancelled, "The server is shutting down.");
            }

            if (_active.Count >= MaxRuns)
            {
                throw ControlErrors.Make(ControlErrors.TooManyRuns, $"At most {MaxRuns} sequence runs at the same time; stop_sequence one first.");
            }

            if (_active.Any(r => r.Device.Id == device.Id && r.Channel == channel))
            {
                throw ControlErrors.Make(ControlErrors.ChannelBusy, $"A sequence run is active on channel {channel} of '{device.Id}'; stop_sequence first.");
            }

            run = new SequenceRun(++_nextId, sequence.Id, sequence.Name, device, channel, invert, servo, sequence.Loop, sequence.Interpolate, points, _time.GetUtcNow(), maxMs);
            FirstWrite(run, generation);
            _active.Add(run);
        }

        EnsureTimer();
        _audit.Info($"sequence run {run.Id} started seq='{run.SequenceName}' dev={device.Id} ch={channel} invert={invert} maxMs={maxMs}");
        return run;
    }

    /// <summary>
    /// Stops runs at once: writes 0 and ends them with the reason <c>stopped</c>.
    /// </summary>
    /// <param name="selector">Which runs.</param>
    /// <returns>The runs that were ended by this call.</returns>
    public IReadOnlyList<SequenceRun> Stop(Func<SequenceRun, bool> selector)
    {
        var stopped = new List<SequenceRun>();
        foreach (var run in ActiveRuns().Where(selector))
        {
            lock (run)
            {
                if (!run.Ended)
                {
                    Finish(run, "stopped");
                    stopped.Add(run);
                }
            }
        }

        return stopped;
    }

    /// <summary>
    /// One tick of every active run. Called by the timer; public so tests can drive it with a fake clock.
    /// </summary>
    public void Tick()
    {
        // A slow write must not make ticks pile up.
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            foreach (var run in ActiveRuns())
            {
                lock (run)
                {
                    if (!run.Ended)
                    {
                        TickRun(run);
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
            DisposeTimerWhenIdle();
        }
    }

    // ---- one run ----------------------------------------------------------------------------------------------------------

    private void FirstWrite(SequenceRun run, long? generation)
    {
        SequenceSampler.TryValueAt(run.Points, run.Loop, run.Interpolate, 0, out var value);
        try
        {
            run.Token = _leases.ApplyRun(run.Device, run.Channel, Signed(run, value), run.Servo, LeaseTtlMs, null, generation);
        }
        catch (OutputRefusedException refused)
        {
            throw ControlErrors.Make(refused.Refusal.Code, refused.Refusal.Text);
        }
        catch (LeaseLostException)
        {
            throw ControlErrors.Make(ControlErrors.ChannelBusy, $"Channel {run.Channel} of '{run.Device.Id}' is driven by set_output or the device is not connected; set the value to 0 first.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ControlErrors.Make(ControlErrors.SetFailed, $"Channel {run.Channel} failed: {ex.Message}.");
        }
    }

    // Runs under the run's lock.
    private void TickRun(SequenceRun run)
    {
        var elapsed = (int)Math.Min((_time.GetUtcNow() - run.StartedAt).TotalMilliseconds, int.MaxValue);
        if (elapsed >= run.MaxMs)
        {
            Finish(run, !run.Loop && run.MaxMs >= SequenceSampler.TotalMs(run.Points) ? "completed" : "max_duration");
            return;
        }

        if (!SequenceSampler.TryValueAt(run.Points, run.Loop, run.Interpolate, elapsed, out var value))
        {
            Finish(run, "completed");
            return;
        }

        try
        {
            run.Token = _leases.ApplyRun(run.Device, run.Channel, Signed(run, value), run.Servo, LeaseTtlMs, run.Token);
        }
        catch (LeaseLostException)
        {
            // Another path dropped or replaced the lease (and wrote the zero itself): nothing more is written.
            End(run, ReasonForLostLease(run));
        }
        catch (OutputRefusedException)
        {
            // The guard says no (control off, not owned any more) while the lease was still ours: write the zero ourselves.
            Finish(run, ReasonForLostLease(run));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _audit.Error($"sequence run {run.Id} write failed: {ex.Message}");
            Finish(run, "error");
        }
    }

    // Writes the zero and ends the run. When the zero cannot be written the lease stays in the table (the expiry retries and
    // finally disconnects the device) and the run ends as "error".
    private void Finish(SequenceRun run, string reason)
    {
        try
        {
            if (run.Token is not null)
            {
                _leases.StopRun(run.Device, run.Channel, run.Token);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _audit.Error($"sequence run {run.Id} could not write the final zero ({ex.Message}); the lease expiry takes over");
            reason = "error";
        }

        End(run, reason);
    }

    private void End(SequenceRun run, string reason)
    {
        run.EndReason = reason;
        run.EndedAt = _time.GetUtcNow();
        lock (_lock)
        {
            _active.Remove(run);
            _finished.Add(run);
            if (_finished.Count > KeptFinished)
            {
                _finished.RemoveAt(0);
            }
        }

        _audit.Info($"sequence run {run.Id} ended reason={reason} dev={run.Device.Id} ch={run.Channel}");
    }

    // Why the lease is gone: control switched off, the link or the ownership is gone, another writer took the channel, or a stop.
    private string ReasonForLostLease(SequenceRun run)
    {
        if (_session.CheckActive() is not null)
        {
            return "control_off";
        }

        if (run.Device.DeviceState != DeviceState.Connected)
        {
            return "link_lost";
        }

        if (_session.GetOwned(run.Device) is null)
        {
            return "disconnected";
        }

        return _leases.GetLeases(run.Device.Id).Any(l => l.Channel == run.Channel) ? "interrupted" : "stopped";
    }

    // Stored values are not range checked by the app, so the value is clamped to -1..1 here (NaN counts as 0).
    private static float Signed(SequenceRun run, float value)
    {
        var safe = float.IsNaN(value) ? 0F : Math.Clamp(value, -1F, 1F);
        return run.Invert ? -safe : safe;
    }

    // ---- timer ------------------------------------------------------------------------------------------------------------

    private void EnsureTimer()
    {
        lock (_lock)
        {
            if (_timer is null && !_disposed)
            {
                _timer = _time.CreateTimer(_ => Tick(), null, TimeSpan.FromMilliseconds(TickMs), TimeSpan.FromMilliseconds(TickMs));
            }
        }
    }

    private void DisposeTimerWhenIdle()
    {
        lock (_lock)
        {
            if (_timer is not null && _active.Count == 0)
            {
                _timer.Dispose();
                _timer = null;
            }
        }
    }

    /// <summary>
    /// Whether the timer exists (only while runs are active).
    /// </summary>
    public bool HasTimer
    {
        get { lock (_lock) { return _timer is not null; } }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }

        Stop(_ => true);
    }
}
