// The MQTT client: lifecycle, connection loop with backoff, snapshot publishing and the single sender.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// Owns one MQTT session at a time. A session is: validate the settings, start the features, then loop
/// connect -> publish <c>online</c> + snapshots -> send queued messages until the connection drops -> wait (backoff) -> repeat.
/// Start and stop are serialised, no exception leaves the service (failures only change <see cref="Status"/>), and the
/// password is only handed to the transport (never logged, published or put into a status text).
/// </summary>
public sealed class MqttClientService : IMqttClientService, IMqttSessionActions, IStartable, IDisposable
{
    // Time given to the orderly "offline" message when the session ends.
    private static readonly TimeSpan OfflineTimeout = TimeSpan.FromSeconds(1);

    // Upper bound of one regular publish (it is not cancelled by a session stop, see SendQueuedAsync).
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(5);

    private readonly IMqttSettings _settings;
    private readonly ISecretStore _secrets;
    private readonly IMqttTransport _transport;
    private readonly OutgoingQueue _queue;
    private readonly MqttTopics _topics;
    private readonly IReadOnlyList<IMqttFeature> _features;
    private readonly IReadOnlyList<IMqttSubscriber> _subscribers;
    private readonly TimeProvider _time;
    private readonly Func<double> _random;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger? _logger;

    private CancellationTokenSource? _sessionCts;
    private Task _loop = Task.CompletedTask;
    private MqttStatus _status = new(MqttState.Stopped);

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="settings">User settings.</param>
    /// <param name="secrets">Password storage.</param>
    /// <param name="transport">The connection to the broker.</param>
    /// <param name="queue">Outgoing queue shared with the features.</param>
    /// <param name="topics">Topic builder (the prefix is set at the start of each session).</param>
    /// <param name="features">All publishers, started in this order.</param>
    /// <param name="time">Clock and timer source.</param>
    /// <param name="random">Random numbers in [0, 1) for the backoff jitter.</param>
    /// <param name="loggerFactory">Source of the logger for failures that are otherwise swallowed (optional, tests pass none).</param>
    public MqttClientService(
        IMqttSettings settings,
        ISecretStore secrets,
        IMqttTransport transport,
        OutgoingQueue queue,
        MqttTopics topics,
        IEnumerable<IMqttFeature> features,
        TimeProvider time,
        Func<double> random,
        ILoggerFactory? loggerFactory = null)
    {
        _settings = settings;
        _secrets = secrets;
        _transport = transport;
        _queue = queue;
        _topics = topics;
        _features = [.. features];
        _subscribers = [.. _features.OfType<IMqttSubscriber>()];
        _time = time;
        _random = random;
        _logger = loggerFactory?.CreateLogger(typeof(MqttClientService).FullName!);
    }

    /// <inheritdoc />
    public event EventHandler? StatusChanged;

    /// <inheritdoc />
    public MqttStatus Status => Volatile.Read(ref _status);

    /// <inheritdoc />
    public bool IsEnabled => _settings.Enabled;

    /// <summary>
    /// Autofac calls this when the container is built; starts the session in the background when enabled.
    /// </summary>
    public void Start()
    {
        if (_settings.Enabled)
        {
            _ = Task.Run(RestartAsync);
        }
    }

    /// <inheritdoc />
    public async Task SetEnabledAsync(bool enabled)
    {
        _settings.Enabled = enabled;
        await RestartAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RestartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopSessionAsync().ConfigureAwait(false);
            await StartSessionAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Nothing may escape: the failure becomes the visible status.
            SetStatus(new MqttStatus(MqttState.Error, ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Ends the session (publishing <c>offline</c> best effort). Blocks the caller for at most about
    /// <see cref="OfflineTimeout"/> (1 s) in total, the budget is shared by waiting for the gate and the stop.
    /// </summary>
    public void Dispose()
    {
        try
        {
            var watch = Stopwatch.StartNew();
            if (!_gate.Wait(OfflineTimeout))
            {
                // A transition holds the gate: do not wait longer, but still release held inputs and the like.
                StopFeatures();
                return;
            }

            var left = OfflineTimeout - watch.Elapsed;
            StopSessionAsync().Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }
        catch (Exception)
        {
            // shutting down: nothing useful can be done
        }
    }

    // Validates the settings and launches the connection loop. Runs under the gate.
    private async Task StartSessionAsync()
    {
        if (!_settings.Enabled)
        {
            SetStatus(new MqttStatus(MqttState.Stopped));
            return;
        }

        var prefix = _settings.TopicPrefix;
        if (!MqttTopics.IsValidPrefix(prefix))
        {
            SetStatus(new MqttStatus(MqttState.Error, "invalid topic prefix"));
            return;
        }

        _topics.SetPrefix(prefix);
        var password = await Task.Run(_secrets.Read).ConfigureAwait(false);
        if (!MqttConnectionOptionsFactory.TryCreate(_settings, password, _topics, out var options, out var error))
        {
            SetStatus(new MqttStatus(MqttState.Error, error));
            return;
        }

        _queue.SetActive(true);
        try
        {
            foreach (var feature in _features)
            {
                feature.Start();
            }
        }
        catch (Exception)
        {
            // Undo what was started: without a session token StopSessionAsync would return early, the features would stay
            // active and the next start would subscribe them a second time. Every feature gets its Stop (a Stop must cope with
            // a feature that was never started), then the original failure becomes the visible status in RestartAsync.
            StopFeatures();
            _queue.SetActive(false);
            throw;
        }

        _sessionCts = new CancellationTokenSource();
        var token = _sessionCts.Token;
        SetStatus(new MqttStatus(MqttState.Connecting));
        _loop = Task.Run(() => RunAsync(options, token), CancellationToken.None);
    }

    // Stops the loop, the features and (if connected) says "offline" before disconnecting. Runs under the gate.
    private async Task StopSessionAsync()
    {
        var cts = _sessionCts;
        if (cts is null)
        {
            return;
        }

        _sessionCts = null;
        await cts.CancelAsync().ConfigureAwait(false);

        // Stop the features at once, not only after the loop ended: an in-flight publish may hold the loop for up to
        // PublishTimeout, and until then the control source must not stay active (switched off by the user). Nothing is lost:
        // the features only detach, the loop is cancelled anyway and "offline" is sent afterwards. Features are started only
        // under the gate before the token exists, so this Stop can never run before a Start of the same session.
        StopFeatures();
        await _loop.ConfigureAwait(false);
        cts.Dispose();

        // Again after the loop: it may have called a feature (snapshot, subscriptions) between the first Stop and its end.
        // Stop is safe to repeat.
        StopFeatures();
        _queue.SetActive(false);
        await SayOfflineAsync().ConfigureAwait(false);
        SetStatus(new MqttStatus(MqttState.Stopped));
    }

    // Stops every feature; a failing Stop is isolated so that the others (and the rest of the shutdown) still run.
    private void StopFeatures()
    {
        foreach (var feature in _features)
        {
            try
            {
                feature.Stop();
            }
            catch (Exception ex)
            {
                // best effort: one feature that cannot stop must not keep the others active
                _logger?.LogWarning("MQTT feature {Feature} failed to stop: {Message}", feature.GetType().Name, ex.Message);
            }
        }
    }

    // Orderly end of a connection: retained "offline" (the Last Will only covers broken connections), then disconnect.
    private async Task SayOfflineAsync()
    {
        if (!_transport.IsConnected)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(OfflineTimeout);
        try
        {
            await _transport.PublishAsync(StatusMessage(false), timeout.Token).ConfigureAwait(false);
            await _transport.DisconnectAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // best effort: the broker publishes the Last Will when the connection simply closes
        }
    }

    // The connection loop; it only ends when the session token is cancelled or the broker rejects the credentials.
    private async Task RunAsync(MqttConnectOptions options, CancellationToken stop)
    {
        MqttSendContext.MarkSender();
        var backoff = new ReconnectBackoff(_random);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await ConnectAndSendAsync(options, backoff, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (MqttAuthorizationException ex)
            {
                // Retrying with the same credentials cannot help; wait for a settings change (which restarts the session).
                SetStatus(new MqttStatus(MqttState.Error, ex.Message));
                await WaitUntilCancelledAsync(stop).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                SetStatus(new MqttStatus(MqttState.Reconnecting, ex.Message));
                NotifyConnectionLost();
            }

            if (stop.IsCancellationRequested)
            {
                // Orderly stop: the connection stays open so StopSessionAsync can still publish "offline".
                return;
            }

            _queue.SetConnected(false);
            await DisconnectQuietlyAsync().ConfigureAwait(false);
            if (Status.State != MqttState.Reconnecting)
            {
                SetStatus(new MqttStatus(MqttState.Reconnecting));
            }

            try
            {
                await Task.Delay(backoff.Next(), _time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // One connection from connect to loss. Returns normally when the connection dropped.
    private async Task ConnectAndSendAsync(MqttConnectOptions options, ReconnectBackoff backoff, CancellationToken stop)
    {
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(stop);
        void OnDisconnected(object? sender, EventArgs e)
        {
            // subscribers (control) must react at once, not only when the send loop notices
            NotifyConnectionLost();
            try
            {
                lost.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // an event that was already in flight when this connection ended: nothing left to cancel
            }
        }
        void OnMessageReceived(object? sender, MqttReceived message) => DispatchMessage(message);
        _transport.Disconnected += OnDisconnected;
        _transport.MessageReceived += OnMessageReceived;
        try
        {
            await _transport.ConnectAsync(options, stop).ConfigureAwait(false);
            backoff.Reset();

            // "online" goes out first (directly), then the snapshots of all features are queued.
            _queue.Clear();
            _queue.SetConnected(true);
            await PublishWithoutCancelAsync(StatusMessage(true)).ConfigureAwait(false);
            foreach (var feature in _features)
            {
                feature.PublishSnapshot();
            }

            // subscriptions are part of every connect sequence (clean session: the broker forgets them with the connection)
            await SubscribeAllAsync(lost.Token).ConfigureAwait(false);

            EnqueueDropNotice();
            SetStatus(new MqttStatus(MqttState.Connected));
            await SendQueuedAsync(lost.Token).ConfigureAwait(false);
        }
        finally
        {
            _transport.Disconnected -= OnDisconnected;
            _transport.MessageReceived -= OnMessageReceived;
        }
    }

    /// <inheritdoc />
    public void RequestSnapshot()
    {
        foreach (var feature in _features)
        {
            try
            {
                feature.PublishSnapshot();
            }
            catch (Exception)
            {
                // one failing feature must not keep the others from republishing
            }
        }
    }

    // Issues the subscriptions of all subscribers; a refusal is reported to the subscriber and does not end the session.
    private async Task SubscribeAllAsync(CancellationToken token)
    {
        foreach (var subscriber in _subscribers)
        {
            foreach (var subscription in subscriber.Subscriptions)
            {
                var granted = await _transport.SubscribeAsync(subscription.Filter, subscription.Qos, token).ConfigureAwait(false);
                subscriber.OnSubscribeResult(subscription, granted);
            }
        }
    }

    // Runs on the receive thread of the transport: hands the message to the subscribers (they only parse and enqueue).
    private void DispatchMessage(MqttReceived message)
    {
        foreach (var subscriber in _subscribers)
        {
            try
            {
                subscriber.OnMessage(message, this);
            }
            catch (Exception)
            {
                // a failing subscriber must not break the receive loop
            }
        }
    }

    // Tells the subscribers that the connection is gone; each one is isolated from the others' failures.
    private void NotifyConnectionLost()
    {
        foreach (var subscriber in _subscribers)
        {
            try
            {
                subscriber.OnConnectionLost();
            }
            catch (Exception)
            {
                // best effort
            }
        }
    }

    // Publishes queued messages in order until the connection is lost (token cancelled) or a publish fails.
    private async Task SendQueuedAsync(CancellationToken lost)
    {
        try
        {
            await foreach (var message in _queue.Reader.ReadAllAsync(lost).ConfigureAwait(false))
            {
                await PublishWithoutCancelAsync(message).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested)
        {
            // connection lost or session ended; the caller decides what happens next
        }
    }

    // An in-flight publish is not cancelled by the session token: cancelling a QoS 1 publish that waits for its acknowledgement
    // leaves the MQTT client unable to get the next one acknowledged (seen: the "offline" message of an orderly stop timed out and
    // the broker kept the retained "online"). A lost connection fails the publish by itself; the timeout only bounds a connection
    // that hangs.
    private async Task PublishWithoutCancelAsync(MqttOutgoing message)
    {
        using var timeout = new CancellationTokenSource(PublishTimeout);
        await _transport.PublishAsync(message, timeout.Token).ConfigureAwait(false);
    }

    // After an overflow tell the broker once that messages were lost (warn level, no loop risk: queued directly).
    private void EnqueueDropNotice()
    {
        var dropped = _queue.TakeDropped();
        if (dropped > 0)
        {
            var line = MqttPayloads.LogLine(_time.GetUtcNow(), "warn", "mqtt", $"{dropped} outgoing messages were dropped (queue full)", null);
            _queue.Enqueue(new MqttOutgoing(_topics.Log("warn"), line, MqttPayloads.LogQos(LogLevel.Warning), false));
        }
    }

    private MqttOutgoing StatusMessage(bool online) => new(_topics.Status, MqttPayloads.Status(online), 1, true);

    private async Task DisconnectQuietlyAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(OfflineTimeout);
            await _transport.DisconnectAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // the connection is gone anyway
        }
    }

    private static async Task WaitUntilCancelledAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // session ended
        }
    }

    private void SetStatus(MqttStatus status)
    {
        if (Equals(Volatile.Read(ref _status), status))
        {
            return;
        }

        Volatile.Write(ref _status, status);
        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // a failing listener (e.g. a UI row that cannot reach the UI thread yet) must not fail or abort the session
            _logger?.LogWarning("MQTT status listener failed: {Message}", ex.Message);
        }
    }
}
