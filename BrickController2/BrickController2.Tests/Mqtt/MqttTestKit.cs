// Shared helpers of the MQTT tests: fake clock with timers, fake transport, test device, in-memory preferences.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Helpers;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Settings;
using BrickController2.UI.Services.Preferences;
using Moq;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Manually advanced clock. Timers (used by <c>Task.Delay(delay, timeProvider, token)</c>) fire when the clock passes their due time.
/// </summary>
public sealed class FakeClock : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private long _timestamp = 1000;

    /// <inheritdoc />
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => _now;

    /// <inheritdoc />
    public override long GetTimestamp() => _timestamp;

    /// <inheritdoc />
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state, _now + dueTime);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    /// <summary>
    /// Due times of the timers that are still waiting.
    /// </summary>
    public TimeSpan[] PendingDelays()
    {
        lock (_lock)
        {
            return [.. _timers.Where(t => !t.Done).Select(t => t.Due - _now)];
        }
    }

    /// <summary>
    /// Moves the clock forward and fires the timers that became due.
    /// </summary>
    public void Advance(TimeSpan span)
    {
        _now += span;
        _timestamp += span.Ticks;
        FakeTimer[] due;
        lock (_lock)
        {
            due = [.. _timers.Where(t => !t.Done && t.Due <= _now)];
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    // One timer: fires once, can be disposed (cancelled).
    private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
    {
        public DateTimeOffset Due { get; } = due;

        public bool Done { get; private set; }

        public void Fire()
        {
            Done = true;
            callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose()
        {
            Done = true;
            lock (clock._lock)
            {
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Scriptable transport: records everything, fails connects on demand and can simulate a dropped connection.
/// </summary>
public sealed class FakeTransport : IMqttTransport
{
    private readonly object _lock = new();
    private readonly List<MqttOutgoing> _published = [];
    private readonly Queue<Exception> _connectFailures = new();
    private readonly HashSet<string> _settleSeen = [];
    private int _blockedPublishes;
    private CancellationTokenSource _connection = new();
    private int _cancelledPublishes;

    /// <inheritdoc />
    public event EventHandler? Disconnected;

    /// <inheritdoc />
    public event EventHandler<MqttReceived>? MessageReceived;

    /// <inheritdoc />
    public bool IsConnected { get; private set; }

    /// <summary>
    /// Options of every connect attempt.
    /// </summary>
    public List<MqttConnectOptions> ConnectAttempts { get; } = [];

    /// <summary>
    /// Number of disconnects requested by the service.
    /// </summary>
    public int DisconnectCalls { get; private set; }

    /// <summary>
    /// Messages published so far (copy).
    /// </summary>
    public MqttOutgoing[] Published
    {
        get
        {
            lock (_lock)
            {
                return [.. _published];
            }
        }
    }

    /// <summary>
    /// Makes the next connect attempt fail with this exception.
    /// </summary>
    public void FailNextConnect(Exception exception) => _connectFailures.Enqueue(exception);

    /// <summary>
    /// Simulates a lost connection.
    /// </summary>
    public void Drop()
    {
        IsConnected = false;
        // publishes that wait for an acknowledgement fail, then the next connection starts with a fresh token
        Interlocked.Exchange(ref _connection, new CancellationTokenSource()).Cancel();
        Disconnected?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public Task ConnectAsync(MqttConnectOptions options, CancellationToken token)
    {
        ConnectAttempts.Add(options);
        if (_connectFailures.TryDequeue(out var failure))
        {
            throw failure;
        }

        IsConnected = true;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DisconnectAsync(CancellationToken token)
    {
        DisconnectCalls++;
        IsConnected = false;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Number of publishes that started waiting for <see cref="PublishBlock"/>.
    /// </summary>
    public int BlockedPublishes => Volatile.Read(ref _blockedPublishes);

    /// <summary>
    /// Number of publishes that were cancelled while they waited for <see cref="PublishBlock"/>.
    /// </summary>
    public int CancelledPublishes => Volatile.Read(ref _cancelledPublishes);

    /// <summary>
    /// While set, publishes wait for this task (or for cancellation): simulates a slow broker.
    /// </summary>
    public Task? PublishBlock { get; set; }

    /// <inheritdoc />
    public async Task PublishAsync(MqttOutgoing message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (PublishBlock is { } block)
        {
            Interlocked.Increment(ref _blockedPublishes);
            // a lost connection fails a publish that waits for its acknowledgement (like the real client does)
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Volatile.Read(ref _connection).Token);
            try
            {
                await block.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // a publish that is cancelled by its token while it waits (like a QoS 1 publish waiting for its acknowledgement)
                Interlocked.Increment(ref _cancelledPublishes);
                throw;
            }
        }

        lock (_lock)
        {
            if (message.Topic.StartsWith(SettleTopicPrefix, StringComparison.Ordinal))
            {
                // a settle marker (see ClientRig.SettleAsync): remembered separately, never part of Published
                _settleSeen.Add(message.Topic);
                return;
            }

            _published.Add(message);
        }
    }

    /// <summary>
    /// Topic prefix of the marker messages of <see cref="ClientRig.SettleAsync"/>.
    /// </summary>
    public const string SettleTopicPrefix = "settle-marker/";

    /// <summary>
    /// Whether the marker with this topic reached the transport.
    /// </summary>
    public bool HasSeen(string marker)
    {
        lock (_lock)
        {
            return _settleSeen.Contains(marker);
        }
    }

    /// <inheritdoc />
    public Task<bool> SubscribeAsync(string filter, int qos, CancellationToken token)
    {
        lock (_lock)
        {
            Subscriptions.Add((filter, qos));
        }

        return Task.FromResult(!RefuseSubscriptions);
    }

    /// <summary>
    /// Every subscription request so far (filter, qos), over all connections.
    /// </summary>
    public List<(string Filter, int Qos)> Subscriptions { get; } = [];

    /// <summary>
    /// When set, the broker "refuses" every subscription (like an access control list).
    /// </summary>
    public bool RefuseSubscriptions { get; set; }

    /// <summary>
    /// Raises <see cref="MessageReceived"/> (not used in stage 1, kept for the interface).
    /// </summary>
    public void Receive(MqttReceived message) => MessageReceived?.Invoke(this, message);

    /// <summary>
    /// The published messages of one topic.
    /// </summary>
    public MqttOutgoing[] On(string topic) => [.. Published.Where(m => m.Topic == topic)];
}

/// <summary>
/// Preferences kept in a dictionary.
/// </summary>
public sealed class MemoryPreferences : IPreferencesService
{
    private readonly Dictionary<(string? Section, string Key), object> _values = [];

    /// <inheritdoc />
    public bool ContainsKey(string key, string? section = null) => _values.ContainsKey((section, key));

    /// <inheritdoc />
    public T Get<T>(string key, string? section = null) where T : notnull => Get(key, default(T)!, section);

    /// <inheritdoc />
    public T Get<T>(string key, T defaultValue, string? section = null) where T : notnull
        => _values.TryGetValue((section, key), out var value) ? (T)value : defaultValue;

    /// <inheritdoc />
    public void Set<T>(string key, T value, string? section = null) where T : notnull => _values[(section, key)] = value;
}

/// <summary>
/// Secret store kept in memory.
/// </summary>
public sealed class MemorySecretStore : ISecretStore
{
    /// <summary>
    /// The stored secret.
    /// </summary>
    public string? Secret { get; set; }

    /// <inheritdoc />
    public string? Read() => Secret;

    /// <inheritdoc />
    public void Write(string secret) => Secret = secret.Length == 0 ? null : secret;
}

/// <summary>
/// Fixed environment values.
/// </summary>
public sealed class FakeMqttEnvironment : IMqttEnvironment
{
    /// <inheritdoc />
    public string DeviceName => "DESKTOP-4F2A";

    /// <inheritdoc />
    public string Version => "1.2.3";

    /// <inheritdoc />
    public string Platform => "windows";
}

/// <summary>
/// Device used by the publisher tests; properties can be raised without the MAUI main thread dispatcher.
/// </summary>
public sealed class TestDevice : Device
{
    private readonly int _channels;

    public TestDevice(string address, int channels = 2, string name = "Test", DeviceType type = DeviceType.SBrick)
        : base(name, address, new Mock<IDeviceRepository>().Object)
    {
        _channels = channels;
        TypeOverride = type;
    }

    public DeviceType TypeOverride { get; }

    public override DeviceType DeviceType => TypeOverride;

    public override int NumberOfChannels => _channels;

    public override string BatteryVoltageSign => "V";

    public override Task<DeviceConnectionResult> ConnectAsync(bool reconnect, Action<Device> onDeviceDisconnected, IEnumerable<ChannelConfiguration> channelConfigurations,
        bool startOutputProcessing, bool requestDeviceInformation, CancellationToken token) => throw new NotSupportedException();

    public override Task DisconnectAsync() => Task.CompletedTask;

    public override void SetOutput(int channel, float value)
    {
        // outputs are not part of stage 1
    }

    /// <summary>
    /// Sets a value of the base class property and raises PropertyChanged directly. The base class raises the event through
    /// the MAUI main thread dispatcher, which does not exist in unit tests.
    /// </summary>
    public void Set(string property, string value)
    {
        switch (property)
        {
            case nameof(BatteryVoltage):
                SetField("_batteryVoltage", value);
                break;
            case nameof(FirmwareVersion):
                SetField("_firmwareVersion", value);
                break;
            case nameof(Name):
                SetField("_name", value);
                break;
        }

        RaiseChanged(property);
    }

    /// <summary>
    /// Changes the state and raises the event.
    /// </summary>
    public void SetState(DeviceState state)
    {
        typeof(Device).GetField("_deviceState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, state);
        RaiseChanged(nameof(DeviceState));
    }

    /// <summary>
    /// Raises PropertyChanged directly by invoking the event backing field.
    /// </summary>
    public void RaiseChanged(string propertyName)
    {
        var field = typeof(NotifyPropertyChangedSource).GetField("PropertyChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((PropertyChangedEventHandler?)field.GetValue(this))?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void SetField(string name, string value)
        => typeof(Device).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, value);
}

/// <summary>
/// Polling helper: waits (real time, short) until a condition holds.
/// </summary>
public static class Wait
{
    /// <summary>
    /// Waits up to five seconds (or the given time) for the condition.
    /// </summary>
    public static async Task UntilAsync(Func<bool> condition, string because = "condition", int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"timed out waiting for: {because}");
            }

            await Task.Delay(5);
        }
    }
}

/// <summary>
/// The whole client wired with fakes: settings, transport, queue, features and the service.
/// </summary>
public sealed class ClientRig : IDisposable
{
    private int _settleCounter;

    public ClientRig(bool enabled = true, string broker = "broker", params Device[] devices)
        : this(null, enabled, broker, devices, [])
    {
    }

    /// <summary>
    /// Like the other constructor, with additional features after the built-in ones (e.g. a scripted test feature).
    /// </summary>
    public ClientRig(bool enabled, string broker, Device[] devices, IMqttFeature[] extraFeatures)
        : this(null, enabled, broker, devices, extraFeatures)
    {
    }

    /// <summary>
    /// Like the other constructor, plus one more feature (built from the rig) that is started after the three standard ones;
    /// when it is an <see cref="IMqttFeatureFlag"/> the info publisher reads it.
    /// </summary>
    public ClientRig(Func<ClientRig, IMqttFeature>? extra, bool enabled, string broker, Device[] devices)
        : this(extra, enabled, broker, devices, [])
    {
    }

    private ClientRig(Func<ClientRig, IMqttFeature>? extra, bool enabled, string broker, Device[] devices, IMqttFeature[] extraFeatures)
    {
        Settings.Enabled = enabled;
        Settings.Broker = broker;
        Settings.TopicPrefix = "bc2/test";
        Secrets.Secret = "hunter2";
        Settings.User = "bc2";
        Devices = new System.Collections.ObjectModel.ObservableCollection<Device>(devices);
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(Devices);
        DeviceManager = manager.Object;
        var extraFeature = extra?.Invoke(this);

        Status = new BrickController2.Mqtt.Publishing.StatusPublisher(Queue, Topics, Settings, new FakeMqttEnvironment(), Clock, extraFeature is IMqttFeatureFlag flag ? [flag] : []);
        DevicePublisher = new BrickController2.Mqtt.Publishing.DevicePublisher(manager.Object, Queue, Topics, Preferences);
        Log = new BrickController2.Mqtt.Publishing.MqttLogPipeline(Queue, Topics, Settings, Clock);
        Service = new MqttClientService(Settings, Secrets, Transport, Queue, Topics, [Status, DevicePublisher, Log, .. extraFeature is null ? [] : new[] { extraFeature }, .. extraFeatures], Clock, () => 0.5);
    }

    public FakeClock Clock { get; } = new();
    public FakeTransport Transport { get; } = new();
    public MemorySecretStore Secrets { get; } = new();
    public IDeviceManager DeviceManager { get; private set; } = null!;
    public MemoryPreferences Preferences { get; } = new();
    public MqttSettings Settings { get; } = new(new MemoryPreferences(), new FakeMqttEnvironment());
    public OutgoingQueue Queue { get; } = new();
    public BrickController2.Mqtt.Publishing.MqttTopics Topics { get; } = new();
    public System.Collections.ObjectModel.ObservableCollection<Device> Devices { get; }
    public BrickController2.Mqtt.Publishing.StatusPublisher Status { get; }
    public BrickController2.Mqtt.Publishing.DevicePublisher DevicePublisher { get; }
    public BrickController2.Mqtt.Publishing.MqttLogPipeline Log { get; }
    public MqttClientService Service { get; }

    /// <summary>
    /// Starts the session and waits until the snapshot reached the transport (state Connected and the queue drained).
    /// </summary>
    public async Task StartAsync()
    {
        await Service.RestartAsync();
        await Wait.UntilAsync(() => Service.Status.State == MqttState.Connected, "connected");
        await SettleAsync();
    }

    /// <summary>
    /// Waits until the sender has published everything that was queued before this call. A marker message is queued behind
    /// the pending ones; the queue is FIFO with one sender, so once the transport has seen the marker everything before it
    /// was published (no fixed delay, bounded by <see cref="Wait.UntilAsync"/>).
    /// </summary>
    public async Task SettleAsync()
    {
        var marker = $"{FakeTransport.SettleTopicPrefix}{Interlocked.Increment(ref _settleCounter)}";
        Queue.Enqueue(new MqttOutgoing(marker, string.Empty, 0, false));
        await Wait.UntilAsync(() => Transport.HasSeen(marker), "queue drained");
    }

    public void Dispose() => Service.Dispose();
}
