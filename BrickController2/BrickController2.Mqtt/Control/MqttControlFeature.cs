// The MQTT control source: receives control messages, supervises them with a watchdog and drives the "MQTT 1" input device.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.UI.Services.Background;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// One validated input waiting for the UI thread.
/// </summary>
/// <param name="Type">Button or axis.</param>
/// <param name="Code">Input code.</param>
/// <param name="Value">The value to raise.</param>
internal readonly record struct ControlSample(InputDeviceEventType Type, string Code, float Value);

/// <summary>
/// Feature of the client service that makes MQTT a controller. Active only while "allow control" is on; otherwise it
/// subscribes to nothing, ignores everything and no controller exists.
/// <para>
/// Pipeline: MQTT thread (<see cref="OnMessage"/>: retained/rate/parse/lease checks) -> bounded queue -> UI thread pump ->
/// <see cref="MqttInputDevice"/>. Held inputs are leases (see <see cref="MqttControlLeases"/>); a watchdog timer stops
/// everything when a lease expires. Every failure trigger ends in <see cref="MqttStopAllAction"/>.
/// </para>
/// </summary>
public sealed class MqttControlFeature : IMqttFeature, IMqttSubscriber, IMqttFeatureFlag, IDisposable
{
    private readonly IMqttControlSettings _settings;
    private readonly IMqttSettings _mqttSettings;
    private readonly MqttTopics _topics;
    private readonly MqttControlGate _gate;
    private readonly MqttInputDeviceService _service;
    private readonly MqttStopAllAction _stop;
    private readonly IBackgroundService _background;
    private readonly TimeProvider _time;
    private readonly Action<Action> _dispatch;
    private readonly ILogger _logger;

    private readonly object _sync = new();
    private readonly MqttControlLeases _leases;
    private readonly MqttRateLimiter _messageLimiter;
    private readonly MqttRateLimiter _stopLimiter;
    private readonly Channel<ControlSample> _queue =
        Channel.CreateBounded<ControlSample>(new BoundedChannelOptions(MqttControlOptions.QueueCapacity) { FullMode = BoundedChannelFullMode.Wait });
    private readonly int[] _drops = new int[Enum.GetValues<MqttControlRejection>().Length];
    private readonly int[] _reported = new int[Enum.GetValues<MqttControlRejection>().Length];
    private readonly HashSet<string> _refusedLogged = [];

    private ITimer? _watchdog;
    private bool _active;
    private bool _activity;
    private bool _stopPending;
    private long? _lastRefresh;
    private long _lastSummary;
    private int _pumpScheduled;

    /// <summary>
    /// Creates the feature.
    /// </summary>
    /// <param name="settings">The "allow control" setting.</param>
    /// <param name="mqttSettings">The connection settings (for the security warning).</param>
    /// <param name="topics">Topic builder (the prefix of the session).</param>
    /// <param name="gate">Tells the input device service whether control is active.</param>
    /// <param name="service">Owner of the MQTT controller device.</param>
    /// <param name="stop">The stop-all action.</param>
    /// <param name="background">Source of the sleep event.</param>
    /// <param name="time">Clock and timer source.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    /// <param name="loggerFactory">Source of the logger (category <see cref="MqttControlOptions.LogCategory"/>).</param>
    public MqttControlFeature(
        IMqttControlSettings settings,
        IMqttSettings mqttSettings,
        MqttTopics topics,
        MqttControlGate gate,
        MqttInputDeviceService service,
        MqttStopAllAction stop,
        IBackgroundService background,
        TimeProvider time,
        Action<Action> dispatch,
        ILoggerFactory loggerFactory)
    {
        _settings = settings;
        _mqttSettings = mqttSettings;
        _topics = topics;
        _gate = gate;
        _service = service;
        _stop = stop;
        _background = background;
        _time = time;
        _dispatch = dispatch;
        _logger = loggerFactory.CreateLogger(MqttControlOptions.LogCategory);
        _leases = new MqttControlLeases(time);
        _messageLimiter = new MqttRateLimiter(time, MqttControlOptions.MessagesPerSecond);
        _stopLimiter = new MqttRateLimiter(time, MqttControlOptions.StopAllPerSecond);
        _service.DeviceRemoved = OnDeviceRemoved;
    }

    /// <inheritdoc />
    public string Name => MqttControlOptions.FeatureName;

    /// <inheritdoc />
    public bool IsEnabled => _settings.AllowControl;

    /// <inheritdoc />
    public IReadOnlyList<MqttSubscription> Subscriptions
    {
        get
        {
            // No inbound subscription at all unless control is allowed.
            lock (_sync)
            {
                return _active
                    ? [new MqttSubscription($"{_topics.Prefix}/input/{MqttControlOptions.ControllerNumber}/#", 0), new MqttSubscription($"{_topics.Prefix}/cmd/+", 1)]
                    : [];
            }
        }
    }

    /// <inheritdoc />
    public void Start()
    {
        var allow = _settings.AllowControl;
        lock (_sync)
        {
            _active = allow;
            if (!allow)
            {
                return;
            }

            ResetSession();
            _watchdog = _time.CreateTimer(OnWatchdogTick, null, MqttControlOptions.WatchdogTick, Timeout.InfiniteTimeSpan);
        }

        _gate.Set(true);
        _background.ApplicationSleepEvent += OnSleep;
        // The manager creates and removes input devices on the UI thread (like the gamepad services). The session may start before
        // the first window exists (the dispatcher then throws, e.g. "Unable to find main thread."): nobody can listen yet, and the
        // manager calls MqttInputDeviceService.Initialize when the first listener appears, which adds the device because the gate
        // is already set (above). A listener needs a window, so a failing dispatch cannot hide a listener that is already there.
        TryDispatch(_service.Attach, "attach the input device");
    }

    /// <inheritdoc />
    public void Stop()
    {
        lock (_sync)
        {
            if (!_active)
            {
                return;
            }
        }

        // still active here: the stop needs the device to release the held inputs
        StopAll("MQTT session ended or control switched off", unconditional: false);
        lock (_sync)
        {
            // Inactive and queue emptied in one lock: an input that raced the stop cannot leave a sample behind that the
            // next session (or the UI pump) would replay.
            _active = false;
            ForgetHeldInputs();
            _watchdog?.Dispose();
            _watchdog = null;
        }

        _gate.Set(false);
        _background.ApplicationSleepEvent -= OnSleep;
        // without a UI thread (app shutting down) there is nothing to remove it from: the session must still end cleanly
        TryDispatch(_service.Detach, "detach the input device");
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        // the control source publishes nothing; the flag is part of the info topic (StatusPublisher)
    }

    /// <inheritdoc />
    public void OnMessage(MqttReceived message, IMqttSessionActions session)
    {
        lock (_sync)
        {
            if (!_active)
            {
                return;
            }
        }

        if (message.Retain)
        {
            // only the replay at subscribe time carries RETAIN=1: an old state must never move a motor
            Count(MqttControlRejection.Retained);
            return;
        }

        var parsed = MqttControlParser.Parse(_topics.Prefix, message.Topic, message.Payload);
        switch (parsed.Kind)
        {
            case MqttControlKind.Invalid:
                Count(parsed.Rejection);
                break;
            case MqttControlKind.StopAll:
                OnStopAllCommand();
                break;
            case MqttControlKind.Refresh:
                OnRefreshCommand(session);
                break;
            default:
                OnInput(parsed);
                break;
        }
    }

    /// <inheritdoc />
    public void OnSubscribeResult(MqttSubscription subscription, bool granted)
    {
        if (!granted)
        {
            bool first;
            lock (_sync)
            {
                first = _refusedLogged.Add(subscription.Filter);
            }

            if (first)
            {
                _logger.LogWarning("The broker refused the subscription {Filter}: MQTT control is not available (check the broker access rules)", subscription.Filter);
            }

            return;
        }

        // the input subscription is the one that opens the door: warn at every connect when the connection is weak
        if (subscription.Filter.EndsWith("/#", StringComparison.Ordinal) && MqttControlSecurity.Warning(_mqttSettings) is { } warning)
        {
            _logger.LogWarning("MQTT {Warning}", warning);
        }
    }

    /// <inheritdoc />
    public void OnConnectionLost()
    {
        bool active;
        lock (_sync)
        {
            active = _active;
        }

        if (active)
        {
            StopAll("connection to the broker lost", unconditional: false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            _watchdog?.Dispose();
            _watchdog = null;
            _active = false;
        }

        _background.ApplicationSleepEvent -= OnSleep;
    }

    // ---- inbound handling (MQTT thread) --------------------------------------------------------------------------------

    private void OnStopAllCommand()
    {
        // The token and the pending flag change together under _sync (lock order: _sync, then the limiter's own lock, which never
        // takes _sync): an accepted request cancels a postponed stop of an earlier refused one, a request refused after it
        // gets its own. The stop itself runs outside the lock.
        bool run;
        lock (_sync)
        {
            run = _stopLimiter.TryTake();
            _stopPending = !run && _active;
        }

        // second barrier (after the rate limiter, so a flood never pays for the settings read): the switch may have been
        // turned off while the session is still ending (the restart follows)
        if (run && !_settings.AllowControl)
        {
            return;
        }

        if (run)
        {
            // an explicit command always runs, even if MQTT did not move anything before
            StopAll("cmd/stop_all received", unconditional: true);
        }
        else
        {
            // Flood protection: not more than the limit runs, but a request is never lost. It is remembered and the watchdog
            // performs one stop as soon as the bucket has a token, which is after the last request of the flood.
            Count(MqttControlRejection.RateLimited);
        }
    }

    // Watchdog step: performs the stop that was postponed by the rate limit (any number of requests give one stop).
    private void RunPendingStop()
    {
        lock (_sync)
        {
            if (!_stopPending || !_active || !_stopLimiter.TryTake())
            {
                return;
            }

            _stopPending = false;
        }

        StopAll("cmd/stop_all received (postponed by the rate limit)", unconditional: true);
    }

    private void OnRefreshCommand(IMqttSessionActions session)
    {
        lock (_sync)
        {
            var now = _time.GetTimestamp();
            if (_lastRefresh is { } last && _time.GetElapsedTime(last, now) < MqttControlOptions.RefreshMinInterval)
            {
                Count(MqttControlRejection.RateLimited);
                return;
            }

            _lastRefresh = now;
        }

        if (_settings.AllowControl)
        {
            session.RequestSnapshot();
        }
    }

    // button, axis and heartbeat messages share one rate limit
    private void OnInput(MqttControlParse parsed)
    {
        if (!_messageLimiter.TryTake())
        {
            Count(MqttControlRejection.RateLimited);
            return;
        }

        // second barrier (see OnStopAllCommand): read only for messages that passed the rate limiter
        if (!_settings.AllowControl)
        {
            return;
        }

        if (parsed.Kind == MqttControlKind.Alive)
        {
            OnHeartbeat(parsed.Value);
            return;
        }

        var key = new MqttControlKey(parsed.EventType, parsed.Code);
        // a hold lasts at most the "max hold time" setting (longer requests are clamped, not rejected); read before the lock
        var holdFor = parsed.IsHold ? TimeSpan.FromSeconds(Math.Min(parsed.HoldSeconds, _settings.MaxHoldSeconds)) : TimeSpan.Zero;
        var queueFull = false;
        lock (_sync)
        {
            if (!_active)
            {
                return;
            }

            // the lease is refreshed at receive time, so a slow UI thread cannot expire it
            var decision = parsed.IsHold
                ? _leases.OfferHold(key, neutral: parsed.Value == 0f, holdFor)
                : _leases.Offer(key, neutral: parsed.Value == 0f);
            if (decision != MqttLeaseDecision.Accept)
            {
                Count(decision == MqttLeaseDecision.Blocked ? MqttControlRejection.Blocked : MqttControlRejection.TooManyKeys);
                return;
            }

            _activity |= parsed.Value != 0f;
            queueFull = !_queue.Writer.TryWrite(new ControlSample(parsed.EventType, parsed.Code, parsed.Value));
        }

        if (queueFull)
        {
            // the UI thread cannot keep up (stalled for seconds): do not let the backlog replay later
            StopAll("control queue overflow", unconditional: true);
            return;
        }

        if (parsed.IsHold && parsed.Value != 0f)
        {
            // the new deadline may be earlier than the next regular tick (a short tap)
            Rearm();
        }

        SchedulePump();
    }

    private void OnHeartbeat(float value)
    {
        lock (_sync)
        {
            if (value == 0f)
            {
                _leases.DisarmSession();
            }
            else
            {
                _leases.BeatSession();
            }
        }
    }

    // ---- the stop ------------------------------------------------------------------------------------------------------

    // Forgets everything held, then stops the outputs. A conditional stop (connection lost, session end, sleep) only runs when
    // MQTT moved something or armed the heartbeat: otherwise it would disturb a model that is driven by a physical gamepad.
    private void StopAll(string reason, bool unconditional)
    {
        lock (_sync)
        {
            // a postponed stop_all makes the stop unconditional: the request must not be lost to a conditional stop that finds nothing
            if (!unconditional && !_activity && !_leases.SessionArmed && !_stopPending)
            {
                return;
            }

            // this stop runs after every request seen so far, so it also serves a postponed one
            _stopPending = false;
            ForgetHeldInputs();
        }

        _stop.Run(reason);
    }

    // Blocks the held inputs until they are neutral again, clears leases/heartbeat and drops queued samples. Needs _sync.
    private void ForgetHeldInputs()
    {
        _leases.BlockAndClear();
        _activity = false;
        while (_queue.Reader.TryRead(out _))
        {
            // a queued press must not fire after the stop
        }
    }

    // The manager removed the device (last listener left): held inputs are blocked until neutral, nothing is stopped.
    private void OnDeviceRemoved()
    {
        lock (_sync)
        {
            if (_active)
            {
                ForgetHeldInputs();
            }
        }
    }

    private void OnSleep(object? sender, EventArgs e) => StopAll("application went to background", unconditional: false);

    // ---- watchdog ------------------------------------------------------------------------------------------------------

    private void OnWatchdogTick(object? state)
    {
        try
        {
            RunPendingStop();
            ExpireHolds();
            CheckLeases();
            LogDropSummary();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("MQTT control watchdog step failed: {Message}", ex.Message);
        }
        finally
        {
            Rearm();
        }
    }

    // A hold whose deadline passed ends normally: the neutral value goes through the same queue as every input (no stop, the
    // other inputs keep running; a toggle or sequence button is just released, like a physical release).
    private void ExpireHolds()
    {
        var expiredAny = false;
        var queueFull = false;
        lock (_sync)
        {
            if (!_active)
            {
                return;
            }

            foreach (var key in _leases.TakeExpiredHolds())
            {
                expiredAny = true;
                _logger.LogDebug("MQTT hold of input {Key} ended", key);
                if (!_queue.Writer.TryWrite(new ControlSample(key.Type, key.Code, 0f)))
                {
                    queueFull = true;
                    break;
                }
            }
        }

        if (queueFull)
        {
            StopAll("control queue overflow", unconditional: true);
        }
        else if (expiredAny)
        {
            SchedulePump();
        }
    }

    private void CheckLeases()
    {
        string? reason = null;
        lock (_sync)
        {
            if (!_active)
            {
                return;
            }

            if (_leases.TryFindExpired(out var key))
            {
                reason = $"watchdog: input {key} was not repeated within {MqttControlOptions.LeaseTimeout.TotalMilliseconds:0} ms";
            }
            else if (_leases.SessionExpired())
            {
                reason = $"watchdog: heartbeat input/{MqttControlOptions.ControllerNumber}/alive silent for more than {MqttControlOptions.LeaseTimeout.TotalMilliseconds:0} ms";
            }
        }

        if (reason is not null)
        {
            StopAll(reason, unconditional: true);
        }
    }

    // The timer fires once; a new one is created after each run (also works with a fake clock).
    private void Rearm()
    {
        lock (_sync)
        {
            if (!_active)
            {
                return;
            }

            // normally the regular tick; earlier when a hold deadline is nearer (but never busier than the minimum delay)
            var due = MqttControlOptions.WatchdogTick;
            if (_leases.TryGetNextHoldDeadline(out var remaining))
            {
                due = TimeSpan.FromTicks(Math.Min(due.Ticks, Math.Max(remaining.Ticks, MqttControlOptions.MinTimerDelay.Ticks)));
            }

            _watchdog?.Dispose();
            _watchdog = _time.CreateTimer(OnWatchdogTick, null, due, Timeout.InfiniteTimeSpan);
        }
    }

    // ---- UI pump -------------------------------------------------------------------------------------------------------

    // Exactly one drain is scheduled at a time; order of the samples is preserved (a tap "1" then "0" is never merged).
    private void SchedulePump()
    {
        if (Interlocked.Exchange(ref _pumpScheduled, 1) == 0 && !TryDispatch(Drain, "start the input pump"))
        {
            // nothing will run Drain: allow the next message to try again instead of blocking the pump forever
            Volatile.Write(ref _pumpScheduled, 0);
        }
    }

    // Posts an action to the UI thread. The dispatcher throws while no UI thread exists (before the first window, at shutdown);
    // that must never fail the MQTT session or its receive thread. Returns whether the action was posted.
    private bool TryDispatch(Action action, string purpose)
    {
        try
        {
            _dispatch(action);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            // the expected case: no UI thread yet (or any more)
            _logger.LogDebug("MQTT control could not {Purpose}: {Message}", purpose, ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            // unexpected: still never fails the session, but leaves a trace
            _logger.LogWarning("MQTT control could not {Purpose}: {Message}", purpose, ex.Message);
            return false;
        }
    }

    // Runs on the UI thread: hands a bounded batch to the input device, then re-posts itself if more is waiting.
    private void Drain()
    {
        for (var handled = 0; handled < MqttControlOptions.DrainBatch && _queue.Reader.TryRead(out var sample); handled++)
        {
            try
            {
                if (_service.TryGetDevice(out var device))
                {
                    device.Offer(sample.Type, sample.Code, sample.Value);
                }
            }
            catch (Exception ex)
            {
                // a failing listener must not stop the pump
                _logger.LogWarning("MQTT control event failed: {Message}", ex.Message);
            }
        }

        Volatile.Write(ref _pumpScheduled, 0);
        if (_queue.Reader.Count > 0)
        {
            SchedulePump();
        }
    }

    // ---- bookkeeping ---------------------------------------------------------------------------------------------------

    // New session: forget everything of the previous one. Needs _sync.
    private void ResetSession()
    {
        _leases.Reset();
        _activity = false;
        _stopPending = false;
        _lastRefresh = null;
        _refusedLogged.Clear();
        _messageLimiter.Reset();
        _stopLimiter.Reset();
        while (_queue.Reader.TryRead(out _))
        {
            // leftovers of an old session
        }

        Array.Clear(_drops);
        Array.Clear(_reported);
        _lastSummary = _time.GetTimestamp();
    }

    private void Count(MqttControlRejection reason) => Interlocked.Increment(ref _drops[(int)reason]);

    /// <summary>
    /// How many messages were dropped for a reason in this session (for tests and diagnostics).
    /// </summary>
    /// <param name="reason">The reason.</param>
    public int DroppedCount(MqttControlRejection reason) => Volatile.Read(ref _drops[(int)reason]);

    // At most one summary line per second, reasons only (payloads and topics of strangers are never logged).
    private void LogDropSummary()
    {
        var now = _time.GetTimestamp();
        if (_time.GetElapsedTime(_lastSummary, now) < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _lastSummary = now;
        var text = new StringBuilder();
        foreach (var reason in Enum.GetValues<MqttControlRejection>())
        {
            // _drops counts the whole session, _reported remembers what an earlier summary already said
            var total = Volatile.Read(ref _drops[(int)reason]);
            var count = total - _reported[(int)reason];
            _reported[(int)reason] = total;
            if (reason != MqttControlRejection.None && count > 0)
            {
                text.Append(text.Length == 0 ? string.Empty : ", ").Append(reason).Append('=').Append(count);
            }
        }

        if (text.Length > 0)
        {
            _logger.LogWarning("MQTT control dropped messages: {Summary}", text.ToString());
        }
    }
}
