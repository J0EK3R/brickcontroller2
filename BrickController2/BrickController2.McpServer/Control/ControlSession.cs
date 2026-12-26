// Lifecycle and safety of the MCP-owned connections: emergency stop, takeover by a page, connection loss.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Tools;
using BrickController2.UI.Services.Background;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Result of releasing a connection.
/// </summary>
/// <param name="StoppedChannels">Channels that were set to zero.</param>
/// <param name="State">Device state afterwards.</param>
/// <param name="TimedOut">True when the disconnect did not finish in time (the device keeps closing).</param>
/// <param name="UiUnavailable">True when the UI thread did not start the disconnect.</param>
public sealed record ReleaseOutcome(IReadOnlyList<int> StoppedChannels, DeviceState State, bool TimedOut, bool UiUnavailable);

/// <summary>
/// Singleton that ties the control features together. All stop paths (<see cref="EmergencyStop"/>, lease expiry, losing a
/// connection) run on the calling or timer thread and never wait for the UI thread. Only the disconnect that follows a
/// stop is handed to the UI thread, bounded in time, and its failure never undoes the stop.
/// Triggers: server stop/restart/error, "allow control" switched off, "allow raw" switched off, app sleep, container
/// dispose, the <c>stop_all</c> tool, a page taking a device over, a lost connection, a failing lease expiry.
/// </summary>
public sealed class ControlSession : IStartable, IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RawStopWait = TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// Time a changed output (in practice the zero of a stop) needs to be on air before the device may be disconnected: output
    /// loop pickup (up to 100 ms) + advertiser callback (up to 100 ms) + two advertising events (about 136 ms each). Tests may change it.
    /// </summary>
    internal TimeSpan MinZeroHold { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Hard upper limit of every zero hold (also of the blocking wait in <see cref="Dispose"/>). Tests may change it.
    /// </summary>
    internal TimeSpan MaxZeroHold { get; set; } = TimeSpan.FromMilliseconds(1500);

    private readonly IMcpServerService _server;
    private readonly IMcpControlSettings _settings;
    private readonly Lazy<IBackgroundService> _background;
    private readonly ConnectionRegistry _registry;
    private readonly OutputLeaseManager _leases;
    private readonly RawSender _raw;
    private readonly RawAdvertiser _advertiser;
    private readonly IUiDispatcher _dispatcher;
    private readonly ControlAudit _audit;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly PendingConnects _pendingConnects = new();
    private ITimer? _tickTimer;
    private int _ticking;
    private int _probeFailureLogged;
    private bool _started;
    private bool _disposed;
    private bool _lastControl;
    private bool _lastRaw;

    /// <summary>
    /// Creates the session (the container builds it at startup, heavy dependencies are lazy).
    /// </summary>
    public ControlSession(
        IMcpServerService server,
        IMcpControlSettings settings,
        Lazy<IBackgroundService> background,
        ConnectionRegistry registry,
        OutputLeaseManager leases,
        RawSender raw,
        RawAdvertiser advertiser,
        IUiUsageProbe probe,
        IUiDispatcher dispatcher,
        ControlAudit audit,
        TimeProvider time)
    {
        _server = server;
        _settings = settings;
        _background = background;
        _registry = registry;
        _leases = leases;
        _raw = raw;
        _advertiser = advertiser;
        Probe = probe;
        _dispatcher = dispatcher;
        _audit = audit;
        _time = time;
        _leases.Guard = CheckOutputAllowed;
        // The raw stop fallback zeroes through the lease manager: same device lock as every other write, tracker and leases stay true.
        _raw.ZeroFallback = device => _leases.ZeroDevice(device);
    }

    /// <summary>
    /// The UI usage probe.
    /// </summary>
    public IUiUsageProbe Probe { get; }

    /// <summary>
    /// The UI dispatcher.
    /// </summary>
    public IUiDispatcher Dispatcher => _dispatcher;

    /// <summary>
    /// Subscribes to everything that must stop the motors.
    /// </summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
            _lastControl = _settings.AllowControl;
            _lastRaw = _settings.EffectiveRaw;
        }

        _server.StatusChanged += OnServerStatusChanged;
        _settings.Changed += OnSettingsChanged;
        _leases.ExpiryFailed += OnExpiryFailed;
        _raw.StopFailed += OnRawStopFailed;
        try
        {
            _background.Value.ApplicationSleepEvent += OnApplicationSleep;
        }
        catch (Exception ex)
        {
            _audit.Warning($"sleep stop not available: {ex.Message}");
        }
    }

    /// <summary>
    /// The MCP entry of a device when MCP owns a live connection to it.
    /// </summary>
    /// <param name="device">The device.</param>
    public ConnectionEntry? GetOwned(Device device) => _registry.GetOwned(device);

    /// <summary>
    /// Ids of the devices MCP owns right now.
    /// </summary>
    public IReadOnlyList<string> OwnedDeviceIds() => _registry.McpEntries()
        .Where(e => e.Device is not null && e.Device.DeviceState != DeviceState.Disconnected).Select(e => e.Device!.Id).ToList();

    /// <summary>
    /// Registers a running connect_device call of a device (until the scope is disposed).
    /// </summary>
    /// <param name="device">The device that is connected.</param>
    /// <param name="token">Cancellation of the request.</param>
    public PendingConnects.Scope BeginConnect(Device device, CancellationToken token) => _pendingConnects.Begin(device.Id, token);

    /// <summary>
    /// Whether a connect_device call of the device is still running.
    /// </summary>
    /// <param name="device">The device.</param>
    public bool HasPendingConnect(Device device) => _pendingConnects.IsRunning(device.Id);

    /// <summary>
    /// Cancels the running connect_device call of a device and waits until it has cleaned up.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="timeout">How long to wait for the connect to finish.</param>
    /// <param name="token">Cancellation of the wait.</param>
    public Task<PendingCancelResult> CancelConnectAsync(Device device, TimeSpan timeout, CancellationToken token)
        => _pendingConnects.CancelAsync(device.Id, timeout, _time, token);

    /// <summary>
    /// Records a successful MCP connect and starts watching the connection.
    /// </summary>
    /// <param name="device">The connected device.</param>
    /// <param name="plan">Channel types of the connection.</param>
    public void Adopt(Device device, ChannelPlan plan)
    {
        _registry.Adopt(device, plan);
        lock (_lock)
        {
            if (_tickTimer is null && !_disposed)
            {
                _tickTimer = _time.CreateTimer(_ => _ = TickAsync(), null, TickInterval, TickInterval);
            }
        }
    }

    /// <summary>
    /// Why control is not possible right now (switch off or server not running), or null. Read at every call.
    /// </summary>
    public OutputRefusal? CheckActive()
    {
        if (!_settings.AllowControl)
        {
            return new OutputRefusal(ControlErrors.ControlDisabled, "Device control was switched off.");
        }

        return _server.Status.State != McpServerState.Running
            ? new OutputRefusal(ControlErrors.ControlDisabled, "The MCP server is not running.")
            : null;
    }

    /// <summary>
    /// Why raw sending is not possible for a device right now, or null.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="generation">Stop generation read when the request began (null = not tracked).</param>
    public OutputRefusal? CheckRawAllowed(Device device, long? generation = null)
    {
        if (CheckActive() is { } inactive)
        {
            return inactive;
        }

        if (!_settings.EffectiveRaw)
        {
            return new OutputRefusal(ControlErrors.RawDisabled, "Raw sending was switched off.");
        }

        // A raw drive that starts while an emergency stop runs could finish after the stop looked at the raw locks and holds.
        return StopSeen(generation) ? OutputLeaseManager.StoppingRefusal : CheckOwned(device);
    }

    /// <summary>
    /// Why a raw advertisement is not possible right now (control off, server not running or raw switch off), or null.
    /// </summary>
    /// <param name="generation">Stop generation read when the request began (null = not tracked).</param>
    public OutputRefusal? CheckAdvertiseAllowed(long? generation = null)
        => CheckActive()
            ?? (_settings.EffectiveRaw ? null : new OutputRefusal(ControlErrors.RawDisabled, "Raw sending was switched off."))
            ?? (StopSeen(generation) ? OutputLeaseManager.StoppingRefusal : null);

    /// <summary>
    /// The stop generation to hand to the checks of a new request; read it BEFORE anything else of the request is checked.
    /// </summary>
    public long StopGeneration => _leases.StopGeneration;

    // A stop is running, or began / ended since the request read its generation.
    private bool StopSeen(long? generation) => _leases.IsStopping || (generation is { } g && g != _leases.StopGeneration);

    // Guard of the lease manager: runs under the device lock before every non-zero output.
    private OutputRefusal? CheckOutputAllowed(Device device) => CheckActive() ?? CheckOwned(device);

    private OutputRefusal? CheckOwned(Device device)
    {
        var entry = _registry.Get(device.Id);
        return entry is { Owner: ConnectionOwner.Mcp, Device: not null, Releasing: false } && device.DeviceState == DeviceState.Connected
            ? null
            : new OutputRefusal(ControlErrors.NotOwned, $"Device '{device.Id}' is being released or is not an MCP connection any more.");
    }

    /// <summary>
    /// Callback handed to <c>Device.ConnectAsync</c>: the connection ended. Never blocks (the device calls it from inside its lock).
    /// </summary>
    /// <param name="device">The device.</param>
    public void OnDeviceLost(Device device)
    {
        var entry = _registry.Get(device.Id);
        if (entry is { Owner: ConnectionOwner.Mcp, Device: not null } && !entry.Releasing)
        {
            HandleEnded(entry, "connection lost");
        }
    }

    /// <summary>
    /// Ids of the devices a page or the player uses; an unknown answer (error, timeout, no probe) counts as none.
    /// </summary>
    /// <param name="token">Cancellation.</param>
    public async Task<IReadOnlySet<string>> DevicesInUseAsync(CancellationToken token)
    {
        try
        {
            using var limit = new CancellationTokenSource(ProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
            var ids = await Probe.GetDeviceIdsInUseAsync(linked.Token).WaitAsync(linked.Token);
            Interlocked.Exchange(ref _probeFailureLogged, 0);
            return ids ?? new HashSet<string>();
        }
        catch (Exception ex)
        {
            // Without the probe a page and MCP may both write: say so once, not at every tick.
            if (Interlocked.Exchange(ref _probeFailureLogged, 1) == 0)
            {
                _audit.Warning($"page probe failed, takeover detection is blind until it works again: {ex.Message}");
            }

            return new HashSet<string>();
        }
    }

    /// <summary>
    /// Zeroes every channel of every MCP-owned device and drops all leases and raw holds. Synchronous on the calling
    /// thread, never needs the UI thread, each device and channel in its own try/catch, never throws.
    /// The stop gate of the lease manager is closed for the whole call: an output, raw drive or raw advertisement that
    /// arrives meanwhile is refused (<c>device_busy</c>, retry shortly) instead of being started and then dropped without a
    /// zero. A request after the call works again.
    /// </summary>
    /// <param name="reason">Reason for the audit line.</param>
    /// <param name="waitForRawStop">Whether to wait (bounded) for the raw stop telegram; the zero writes are done in any case.</param>
    /// <returns>The number of dropped leases.</returns>
    public int EmergencyStop(string reason, bool waitForRawStop = true)
    {
        var dropped = 0;
        try
        {
            // Gate first: everything below only has to deal with writers that were already past their check.
            using var gate = _leases.BeginStop();
            var entries = _registry.McpEntries();
            var needStop = new Dictionary<string, Device>();
            dropped = _leases.LeaseCount;
            foreach (var entry in entries)
            {
                // Under the device lock: a concurrent set_output is either finished (and zeroed here) or refused by the gate.
                _leases.ZeroDevice(entry.Device!, out var droppedHold);
                if (droppedHold)
                {
                    needStop[entry.Device!.Id] = entry.Device;
                }
            }

            // Safety net: a lease whose device has no registry entry (any bookkeeping bug) is zeroed as well, so DropAll below can
            // never drop a lease without a zero write. Same device lock as above, no extra locking.
            var covered = entries.Select(e => e.Device!.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var orphan in _leases.LeaseDevices().Where(d => !covered.Contains(d.Id)))
            {
                _audit.Warning($"emergency stop: lease on dev={orphan.Id} has no connection entry, zeroing it anyway");
                _leases.ZeroDevice(orphan, out var droppedHold);
                if (droppedHold)
                {
                    needStop[orphan.Id] = orphan;
                }
            }

            // A raw drive that is still being written is followed by the stop as well (it holds the raw lock, which a drive keeps
            // from its check until its last chunk). A drive that starts from now on is refused by the gate. These stops leave
            // the switches on, so the guards do not help here.
            foreach (var entry in entries.Where(e => _raw.IsBusy(e.Device!)))
            {
                needStop[entry.Device!.Id] = entry.Device!;
            }

            // Last, after the busy check: a drive that finished writing since the zero sweep has its hold in the table and is
            // caught here; a lease that is still left (defence in depth, the gate should have made this impossible) gets its zero.
            _leases.DropAll(out var lateHolds, out var lateLeases);
            foreach (var device in lateHolds)
            {
                needStop[device.Id] = device;
            }

            foreach (var device in lateLeases)
            {
                _audit.Warning($"emergency stop: lease on dev={device.Id} appeared late, zeroing it");
                _leases.ZeroDevice(device);
            }

            // A running raw advertisement is ended too (its stop data goes out first); it counts like a lease.
            if (_advertiser.Terminate(reason))
            {
                dropped++;
            }

            var stops = needStop.Values.Select(d => _raw.SendStopAsync(d, reason)).ToArray();
            if (waitForRawStop && stops.Length > 0)
            {
                Task.WaitAll(stops, RawStopWait);
            }

            _audit.Info($"emergency stop reason={reason} devices={entries.Count} leases={dropped} rawStops={needStop.Count}");
        }
        catch (Exception ex)
        {
            _audit.Error($"emergency stop failed ({reason}): {ex.Message}");
        }

        return dropped;
    }

    /// <summary>
    /// Zeroes the channels of one device, drops its leases and raw hold (the hold's stop telegram is sent) and disconnects it.
    /// A failing disconnect never undoes the stop.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="reason">Reason for the audit line.</param>
    /// <param name="timeout">How long to wait for the disconnect.</param>
    /// <param name="token">Cancellation of the wait.</param>
    /// <param name="toolElapsed">Time the calling tool already spent before the release (audit only).</param>
    public async Task<ReleaseOutcome> ReleaseAsync(Device device, string reason, TimeSpan timeout, CancellationToken token, TimeSpan toolElapsed = default)
    {
        var started = _time.GetTimestamp();
        var entry = _registry.Get(device.Id);
        if (entry is not null)
        {
            entry.Releasing = true;
        }

        var stopped = _leases.ZeroDevice(device, out var hadHold);
        if (hadHold || _raw.IsBusy(device))
        {
            _ = _raw.SendStopAsync(device, reason);
        }

        var zeroMs = ElapsedMs(started);

        // Every raw stop of this device (this one, an emergency stop, an expiring hold) is written before the link is closed.
        await _raw.WaitForStopsAsync(device, TimeSpan.FromSeconds(10));
        var rawMs = ElapsedMs(started);

        // The device stays connected (its output loop keeps sending the zero) until the zero had time to reach the air.
        var hold = await HoldZeroAsync(device, timeout);
        var holdEndMs = ElapsedMs(started);

        _audit.Info($"disconnect dev={device.Id} reason={reason} toolMs={(long)toolElapsed.TotalMilliseconds} zeroMs={zeroMs} rawMs={rawMs} holdMs={(long)hold.TotalMilliseconds} (at {holdEndMs})");
        var timedOut = false;
        var uiUnavailable = false;
        long uiStartMs = -1;
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                // Runs on the UI thread: the time from the start of the release to here is the dispatch latency.
                uiStartMs = ElapsedMs(started);
                return device.DisconnectAsync();
            }, DispatchTimeout, token).WaitAsync(timeout, _time, token);
        }
        catch (UiDispatchTimeoutException)
        {
            uiUnavailable = true;
            _audit.Error($"disconnect dev={device.Id} not started: the UI thread is unavailable (outputs are stopped)");
        }
        catch (TimeoutException)
        {
            timedOut = true;
            _audit.Warning($"disconnect dev={device.Id} did not finish within {timeout.TotalSeconds:0}s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _audit.Error($"disconnect dev={device.Id} failed: {ex.Message}");
        }

        _audit.Info($"disconnected dev={device.Id} reason={reason} uiStartMs={uiStartMs} doneMs={ElapsedMs(started)} state={device.DeviceState}");
        if (entry is not null)
        {
            _registry.Remove(entry);
        }

        return new ReleaseOutcome(stopped, device.DeviceState, timedOut, uiUnavailable);
    }

    // Milliseconds since a timestamp of the session clock.
    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;

    // Waits (never throws, ignores cancellation: a cancelled request still disconnects, safety first) until the last output change of
    // the device is MinZeroHold old. Bounded by MaxZeroHold and half of the caller's timeout; 0 for an idle device.
    private async Task<TimeSpan> HoldZeroAsync(Device device, TimeSpan timeout)
    {
        try
        {
            var wait = _leases.RemainingZeroHold(device, MinZeroHold);
            wait = Min(wait, Min(MaxZeroHold, timeout / 2));
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _time);
            }

            return wait;
        }
        catch (Exception ex)
        {
            _audit.Warning($"zero hold dev={device.Id} failed: {ex.Message}");
            return TimeSpan.Zero;
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>
    /// Releases every MCP-owned device (best effort, in parallel).
    /// </summary>
    /// <param name="reason">Reason for the audit line.</param>
    public async Task ReleaseAllAsync(string reason)
    {
        try
        {
            var devices = _registry.McpEntries().Select(e => e.Device!).ToList();
            await Task.WhenAll(devices.Select(d => ReleaseAsync(d, reason, ReleaseTimeout, CancellationToken.None)));
        }
        catch (Exception ex)
        {
            _audit.Error($"release all failed ({reason}): {ex.Message}");
        }
    }

    /// <summary>
    /// One watchdog round (every 500 ms while MCP owns a connection): detects lost connections and pages that took a
    /// device over. Public so tests can drive it.
    /// </summary>
    public async Task TickAsync()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            await WatchAsync();
        }
        catch (Exception ex)
        {
            _audit.Error($"watchdog failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private async Task WatchAsync()
    {
        foreach (var entry in _registry.McpEntries().Where(e => !e.Releasing && e.Device!.DeviceState != DeviceState.Connected))
        {
            HandleEnded(entry, "connection ended by app or device");
        }

        var owned = _registry.McpEntries().Where(e => !e.Releasing).ToList();
        if (owned.Count == 0)
        {
            DisposeTickTimer();
            return;
        }

        var inUse = await DevicesInUseAsync(CancellationToken.None);
        foreach (var entry in owned.Where(e => inUse.Contains(e.Device!.Id)))
        {
            _audit.Warning($"takeover dev={entry.Device!.Id}: a page uses the device, MCP releases it");
            await ReleaseAsync(entry.Device!, "takeover", ReleaseTimeout, CancellationToken.None);
        }
    }

    // The link is gone: drop the bookkeeping without writing anything.
    private void HandleEnded(ConnectionEntry entry, string reason)
    {
        var device = entry.Device!;
        _leases.DropDevice(device.Id, reason);
        _registry.Remove(entry);
        _audit.Warning($"{reason} dev={device.Id}");
    }

    private void DisposeTickTimer()
    {
        lock (_lock)
        {
            _tickTimer?.Dispose();
            _tickTimer = null;
        }
    }

    // Server stopped, restarting or failed: motors stop and the devices are released.
    private void OnServerStatusChanged(object? sender, EventArgs e)
    {
        if (_server.Status.State == McpServerState.Running || (_registry.McpEntries().Count == 0 && _leases.LeaseCount == 0 && _leases.HoldCount == 0 && !_advertiser.IsActive))
        {
            return;
        }

        EmergencyStop("server-stop", waitForRawStop: false);
        _ = ReleaseAllAsync("server-stop");
    }

    // Switch changes: control off stops and releases everything, raw off only ends raw holds and the raw advertisement.
    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        bool controlWasOn;
        bool rawWasOn;
        var control = _settings.AllowControl;
        var raw = _settings.EffectiveRaw;
        lock (_lock)
        {
            controlWasOn = _lastControl;
            rawWasOn = _lastRaw;
            _lastControl = control;
            _lastRaw = raw;
        }

        if (controlWasOn && !control)
        {
            _audit.Warning("settings off: allow control, stopping and releasing all devices");
            EmergencyStop("control-off", waitForRawStop: false);
            _ = ReleaseAllAsync("control-off");
        }
        else if (rawWasOn && !raw)
        {
            _audit.Warning("settings off: allow raw send, ending raw holds and the raw advertisement");
            _advertiser.Terminate("raw-off");
            foreach (var entry in _registry.McpEntries())
            {
                var device = entry.Device!;
                if (_leases.DropRawHold(device.Id) || _raw.IsBusy(device))
                {
                    _ = _raw.SendStopAsync(device, "raw-off");
                }
            }
        }
    }

    private void OnApplicationSleep(object? sender, EventArgs e) => EmergencyStop("sleep", waitForRawStop: false);

    // The raw stop telegram could not be written: last resort is to disconnect. The hub has no known failsafe, so the motor
    // may keep running; the disconnect at least ends the session and its own zero values may still get through.
    private void OnRawStopFailed(Device device)
    {
        var entry = _registry.Get(device.Id);
        if (entry is { Owner: ConnectionOwner.Mcp, Device: not null, Releasing: false })
        {
            _ = ReleaseAsync(device, "raw-stop-fail", ReleaseTimeout, CancellationToken.None);
        }
    }

    private void OnExpiryFailed(Device device) => _ = ReleaseAsync(device, "lease-fail", ReleaseTimeout, CancellationToken.None);

    // The process may end right after the dispose and takes the advertising sets with it: give the zero of the stop that just ran the
    // time to reach the air (blocking, the dispose is synchronous). The largest remaining hold of the MCP-owned devices, at most
    // MaxZeroHold; nothing when no device was driven shortly before.
    private void WaitForZeroHold()
    {
        try
        {
            var wait = _registry.McpEntries().Select(e => _leases.RemainingZeroHold(e.Device!, MinZeroHold)).DefaultIfEmpty(TimeSpan.Zero).Max();
            wait = Min(wait, MaxZeroHold);
            if (wait > TimeSpan.Zero)
            {
                _audit.Info($"dispose waits {(long)wait.TotalMilliseconds} ms for the zero telegram");
                Task.Delay(wait, _time).Wait();
            }
        }
        catch (Exception ex)
        {
            _audit.Warning($"zero hold at dispose failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        EmergencyStop("dispose");
        WaitForZeroHold();
        DisposeTickTimer();
        _server.StatusChanged -= OnServerStatusChanged;
        _settings.Changed -= OnSettingsChanged;
        _leases.ExpiryFailed -= OnExpiryFailed;
        _raw.StopFailed -= OnRawStopFailed;
        try
        {
            if (_background.IsValueCreated)
            {
                _background.Value.ApplicationSleepEvent -= OnApplicationSleep;
            }
        }
        catch
        {
            // the container is going down anyway
        }
    }
}
