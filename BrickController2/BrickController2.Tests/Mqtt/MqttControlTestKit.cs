// Shared helpers of the MQTT control tests: recording devices, a controllable UI dispatcher and a rig that wires the control
// source with a real input device manager and a fake clock.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.InputDeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.UI.Services.Background;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Device that records every output write; can be connected and told to fail.
/// </summary>
public sealed class RecordingDevice : Device
{
    private readonly int _channels;
    private readonly object _lock = new();
    private readonly List<(int Channel, float Value)> _writes = [];

    public RecordingDevice(string address, int channels = 2, bool connected = true)
        : base("Recording", address, new Mock<IDeviceRepository>().Object)
    {
        _channels = channels;
        if (connected)
        {
            Connect();
        }
    }

    /// <summary>
    /// When set, every write throws (a device whose link broke).
    /// </summary>
    public bool Failing { get; set; }

    /// <summary>
    /// The toggle macro invocations the device executed (true = on, false = off).
    /// </summary>
    public List<bool?> MacroCalls { get; } = [];

    public override DeviceType DeviceType => DeviceType.SBrick;

    public override bool SupportsMacros => true;

    public override IReadOnlyList<BrickController2.DeviceManagement.Macros.MacroDescriptor> AvailableMacros =>
        [new BrickController2.DeviceManagement.Macros.MacroDescriptor("t", "toggle", BrickController2.DeviceManagement.Macros.MacroScope.Channel, BrickController2.DeviceManagement.Macros.MacroKind.Toggle)];

    public override Task<bool> ExecuteMacroAsync(BrickController2.DeviceManagement.Macros.MacroInvocation invocation, CancellationToken token)
    {
        lock (MacroCalls)
        {
            MacroCalls.Add(invocation.IsActive);
        }

        return Task.FromResult(true);
    }

    public override int NumberOfChannels => _channels;

    public override string BatteryVoltageSign => "V";

    public override float AccelarationStep => 0.1f;

    /// <summary>
    /// Every write so far (copy).
    /// </summary>
    public (int Channel, float Value)[] Writes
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
    /// The last value written to a channel, or null.
    /// </summary>
    public float? Last(int channel) => Writes.Where(w => w.Channel == channel).Select(w => (float?)w.Value).LastOrDefault();

    /// <summary>
    /// Marks the device as connected (the state field of the base class is private).
    /// </summary>
    public void Connect() => typeof(Device).GetField("_deviceState", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, DeviceState.Connected);

    public override Task<DeviceConnectionResult> ConnectAsync(bool reconnect, Action<Device> onDeviceDisconnected, IEnumerable<ChannelConfiguration> channelConfigurations,
        bool startOutputProcessing, bool requestDeviceInformation, CancellationToken token) => throw new NotSupportedException();

    public override Task DisconnectAsync() => Task.CompletedTask;

    public override void SetOutput(int channel, float value)
    {
        if (Failing)
        {
            throw new InvalidOperationException("link broken");
        }

        lock (_lock)
        {
            _writes.Add((channel, value));
        }
    }
}

/// <summary>
/// Stands for the UI thread: runs actions inline, queues them, or never runs them (a blocked UI thread).
/// </summary>
public sealed class TestDispatcher
{
    private readonly Queue<Action> _queued = new();

    /// <summary>
    /// How actions are handled.
    /// </summary>
    public DispatchMode Mode { get; set; } = DispatchMode.Inline;

    /// <summary>
    /// Number of actions that were posted.
    /// </summary>
    public int Posted { get; private set; }

    public void Post(Action action)
    {
        Posted++;
        switch (Mode)
        {
            case DispatchMode.Inline:
                action();
                break;
            case DispatchMode.Queue:
                _queued.Enqueue(action);
                break;
            case DispatchMode.NoMainThread:
                // what MainThread.BeginInvokeOnMainThread does on Windows while no window exists
                throw new InvalidOperationException("Unable to find main thread.");
            case DispatchMode.Faulty:
                throw new NotSupportedException("boom");
        }
    }

    /// <summary>
    /// Runs what was queued (in order, including actions that are queued meanwhile).
    /// </summary>
    public void RunQueued()
    {
        while (_queued.TryDequeue(out var action))
        {
            action();
        }
    }
}

public enum DispatchMode
{
    Inline,
    Queue,
    Blocked,
    NoMainThread,
    Faulty,
}

/// <summary>
/// Background service whose sleep event is raised by the test.
/// </summary>
public sealed class FakeBackgroundService : IBackgroundService
{
    public event EventHandler<EventArgs>? ApplicationSleepEvent;

    public event EventHandler<EventArgs>? ApplicationResumeEvent;

    public void Sleep() => ApplicationSleepEvent?.Invoke(this, EventArgs.Empty);

    public void Resume() => ApplicationResumeEvent?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// Collects the log lines of all categories.
/// </summary>
public sealed class CapturingLoggerFactory : ILoggerFactory
{
    private readonly List<(LogLevel Level, string Category, string Message)> _lines = [];

    public (LogLevel Level, string Category, string Message)[] Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerFactory owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._lines)
            {
                owner._lines.Add((logLevel, category, formatter(state, exception)));
            }
        }
    }
}

/// <summary>
/// Counts the snapshot requests of the control source.
/// </summary>
public sealed class CountingSession : IMqttSessionActions
{
    public int Snapshots { get; private set; }

    public void RequestSnapshot() => Snapshots++;
}

/// <summary>
/// The control source wired like in the app, with a real <see cref="InputDeviceManagerService"/>, a fake clock and a
/// controllable UI dispatcher. <see cref="Events"/> records what a listener of the manager sees.
/// </summary>
public sealed class ControlRig : IDisposable
{
    public const string Prefix = "bc2/test";

    private readonly Mock<IDeviceManager> _deviceManager = new();

    public ControlRig(bool allowControl = true, params RecordingDevice[] devices)
    {
        Devices = new ObservableCollection<Device>(devices);
        _deviceManager.SetupGet(m => m.Devices).Returns(Devices);
        foreach (var device in devices)
        {
            var id = device.Id;
            _deviceManager.Setup(m => m.GetDeviceById(id)).Returns(device);
        }

        Settings = new MqttSettings(new MemoryPreferences(), new FakeMqttEnvironment()) { Broker = "broker.local", User = "bc2", Tls = MqttTlsMode.On };
        ControlSettings = new MqttControlSettings(new MemoryPreferences()) { AllowControl = allowControl };
        Topics.SetPrefix(Prefix);
        Service = new MqttInputDeviceService(Manager, Gate, NullLogger<MqttInputDeviceService>.Instance);
        Stop = new MqttStopAllAction(_deviceManager.Object, Service, Dispatcher.Post, Logs);
        // the static playback registry is shared with other tests: a rig stops no playbacks unless a test wires its own
        Stop.StopPlaybacks = () => { };
        Feature = new MqttControlFeature(ControlSettings, Settings, Topics, Gate, Service, Stop, Background, Clock, Dispatcher.Post, Logs);
    }

    public FakeClock Clock { get; } = new();

    /// <summary>
    /// The mocked device manager: <c>Devices</c> and <c>GetDeviceById</c> know the recording devices.
    /// </summary>
    public IDeviceManager DeviceManager => _deviceManager.Object;

    public TestDispatcher Dispatcher { get; } = new();
    public FakeBackgroundService Background { get; } = new();
    public CapturingLoggerFactory Logs { get; } = new();
    public CountingSession Session { get; } = new();
    public InputDeviceManagerService Manager { get; } = new();
    public MqttControlGate Gate { get; } = new();
    public MqttTopics Topics { get; } = new();
    public MqttSettings Settings { get; }
    public MqttControlSettings ControlSettings { get; }
    public ObservableCollection<Device> Devices { get; }
    public MqttInputDeviceService Service { get; }
    public MqttStopAllAction Stop { get; }
    public MqttControlFeature Feature { get; }

    /// <summary>
    /// Everything the listener of the manager received, in order: (controller id, type, code, value).
    /// </summary>
    public List<(string Controller, InputDeviceEventType Type, string Code, float Value)> Events { get; } = [];

    /// <summary>
    /// Subscribes a listener to the manager (the first listener makes the manager create the input devices).
    /// </summary>
    public void Listen() => Manager.InputDeviceEvent += OnEvent;

    /// <summary>
    /// Removes the listener again (the last listener makes the manager remove the devices).
    /// </summary>
    public void StopListening() => Manager.InputDeviceEvent -= OnEvent;

    private void OnEvent(object? sender, InputDeviceEventArgs e)
    {
        foreach (var (key, value) in e.InputDeviceEvents)
        {
            Events.Add((e.InputDeviceId, key.EventType, key.EventCode, value));
        }
    }

    /// <summary>
    /// Delivers a message below the prefix as if the broker sent it.
    /// </summary>
    public void Receive(string suffix, string payload, bool retain = false)
        => Feature.OnMessage(new MqttReceived($"{Prefix}/{suffix}", payload, retain), Session);

    /// <summary>
    /// Moves the fake clock in 250 ms steps (the watchdog period), like real time would.
    /// </summary>
    public void Advance(TimeSpan span)
    {
        var step = TimeSpan.FromMilliseconds(250);
        for (var left = span; left > TimeSpan.Zero; left -= step)
        {
            Clock.Advance(left < step ? left : step);
        }
    }

    /// <summary>
    /// The values of the events of one input in the order they were raised.
    /// </summary>
    public float[] ValuesOf(string code) => [.. Events.Where(e => e.Code == code).Select(e => e.Value)];

    public void Dispose() => Feature.Dispose();
}
