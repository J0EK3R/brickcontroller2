// Test helpers of the MCP control tests: clock with working timers, fake BLE stack, fake devices and a harness.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Raw;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Settings;
using BrickController2.UI.Services.Background;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Fake clock whose timers fire when the clock is advanced (no real time involved anywhere).
/// </summary>
public sealed class ControlClock : TimeProvider
{
    private readonly List<ClockTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private long _timestamp = 1000;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => _timestamp;

    /// <summary>
    /// Number of timers that are alive and armed.
    /// </summary>
    public int ActiveTimers
    {
        get { lock (_timers) { return _timers.Count(t => !t.Disposed && t.Due is not null); } }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ClockTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_timers)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    /// <summary>
    /// Moves the clock forward and fires every timer that becomes due, in order.
    /// </summary>
    public void Advance(TimeSpan span)
    {
        var target = _now + span;
        while (true)
        {
            ClockTimer? next;
            lock (_timers)
            {
                _timers.RemoveAll(t => t.Disposed);
                next = _timers.Where(t => t.Due is not null && t.Due <= target).OrderBy(t => t.Due).FirstOrDefault();
            }

            if (next is null)
            {
                break;
            }

            var step = next.Due!.Value - _now;
            if (step > TimeSpan.Zero)
            {
                _now += step;
                _timestamp += step.Ticks;
            }

            next.Fire();
        }

        var rest = target - _now;
        _now = target;
        _timestamp += rest.Ticks;
    }

    private sealed class ClockTimer(ControlClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public DateTimeOffset? Due { get; private set; }

        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
            return true;
        }

        public void Fire()
        {
            Due = _period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero ? null : clock._now + _period;
            callback(state);
        }

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class FakeCharacteristic(Guid uuid) : IGattCharacteristic
{
    public Guid Uuid { get; } = uuid;
}

public sealed class FakeService(Guid uuid, params IGattCharacteristic[] characteristics) : IGattService
{
    public Guid Uuid { get; } = uuid;

    public IEnumerable<IGattCharacteristic> Characteristics { get; } = characteristics;
}

/// <summary>
/// Fake platform BLE device that records every write as text.
/// </summary>
public sealed class FakeBleDevice : IBluetoothLEDevice
{
    public static readonly Guid TwService = Guid.Parse("0000ae30-0000-1000-8000-00805f9b34fb");

    public FakeCharacteristic WriteCharacteristic { get; } = new(new TwProfile().WriteCharacteristic);

    public List<string> Writes { get; } = [];

    public Func<byte[], CancellationToken, Task<bool>>? OnWrite { get; set; }

    public Action<IBluetoothLEDevice>? DisconnectCallback { get; private set; }

    public Action<Guid, byte[]?>? NotificationCallback { get; private set; }

    public bool Connected { get; private set; }

    public bool SinglePassServices { get; set; }

    public BluetoothLEDeviceState State => Connected ? BluetoothLEDeviceState.Connected : BluetoothLEDeviceState.Disconnected;

    public Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(bool autoConnect, Action<Guid, byte[]?> onCharacteristicChanged, Action<IBluetoothLEDevice> onDeviceDisconnected, CancellationToken token)
    {
        Connected = true;
        DisconnectCallback = onDeviceDisconnected;
        NotificationCallback = onCharacteristicChanged;
        IEnumerable<IGattService> services = SinglePassServices ? OnePass() : [new FakeService(TwService, WriteCharacteristic)];
        return Task.FromResult<IEnumerable<IGattService>?>(services);

        // An iterator can only be enumerated once per call, like a lazy platform implementation.
        IEnumerable<IGattService> OnePass()
        {
            yield return new FakeService(TwService, WriteCharacteristic);
        }
    }

    public Task DisconnectAsync()
    {
        Connected = false;
        return Task.CompletedTask;
    }

    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);

    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);

    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult<byte[]?>([1]);

    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token) => WriteNoResponseAsync(characteristic, data, token);

    public async Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
    {
        if (OnWrite is not null && !await OnWrite(data, token))
        {
            return false;
        }

        // Yield like a real BLE write, so concurrent writers actually interleave if the gate were missing.
        await Task.Yield();
        lock (Writes)
        {
            Writes.Add(Describe(data));
        }

        return true;
    }

    public static string Describe(byte[] data) => data.Length == 1 && data[0] == 1 ? "<ACK>" : Encoding.ASCII.GetString(data);

    public string[] Snapshot()
    {
        lock (Writes)
        {
            return [.. Writes];
        }
    }
}

public sealed class FakeBleService : IBluetoothLEService
{
    public Dictionary<string, FakeBleDevice> Devices { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int GetKnownCalls { get; private set; }

    public FakeBleDevice For(string address) => Devices.TryGetValue(address, out var d) ? d : Devices[address] = new FakeBleDevice();

    public Task<bool> IsBluetoothLESupportedAsync() => Task.FromResult(true);

    /// <summary>
    /// Answer of the advertising support check.
    /// </summary>
    public bool AdvertisingSupported { get; set; } = true;

    /// <summary>
    /// Answer of the Bluetooth power check.
    /// </summary>
    public bool BluetoothOn { get; set; } = true;

    /// <summary>
    /// When true, CreateBluetoothLEAdvertiserDevice returns null (platform without an advertiser).
    /// </summary>
    public bool NoAdvertiser { get; set; }

    /// <summary>
    /// When set, StartAdvertiseAsync of the next advertiser device throws it.
    /// </summary>
    public Exception? FailNextStart { get; set; }

    /// <summary>
    /// Every advertiser device the service handed out, in creation order.
    /// </summary>
    public List<FakeAdvertiser> Advertisers { get; } = [];

    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Task.FromResult(AdvertisingSupported);

    public Task<bool> IsBluetoothOnAsync() => Task.FromResult(BluetoothOn);

    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => Task.FromResult(true);

    public Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
    {
        GetKnownCalls++;
        return Task.FromResult<IBluetoothLEDevice?>(For(address));
    }

    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice()
    {
        if (NoAdvertiser)
        {
            return null;
        }

        var advertiser = new FakeAdvertiser { StartFails = FailNextStart };
        FailNextStart = null;
        lock (Advertisers)
        {
            Advertisers.Add(advertiser);
        }

        return advertiser;
    }
}

/// <summary>
/// Advertiser device that records its calls as text ("start ...", "update ...", "stop", "dispose") and can fail on start.
/// </summary>
public sealed class FakeAdvertiser : IBluetoothLEAdvertiserDevice
{
    private readonly List<string> _calls = [];

    /// <summary>
    /// When set, StartAdvertiseAsync throws it.
    /// </summary>
    public Exception? StartFails { get; set; }

    /// <summary>
    /// The recorded calls.
    /// </summary>
    public IReadOnlyList<string> Calls
    {
        get { lock (_calls) { return [.. _calls]; } }
    }

    public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        Add($"start {advertisingIterval} {txPowerLevel} {manufacturerId:X4} {Convert.ToHexString(rawData)}");
        return StartFails is null ? Task.CompletedTask : Task.FromException(StartFails);
    }

    public Task StopAdvertiseAsync()
    {
        Add("stop");
        return Task.CompletedTask;
    }

    public Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
    {
        Add($"update {manufacturerId:X4} {Convert.ToHexString(rawData)}");
        return Task.CompletedTask;
    }

    public void Dispose() => Add("dispose");

    private void Add(string call)
    {
        lock (_calls)
        {
            _calls.Add(call);
        }
    }
}

/// <summary>
/// Device ids of the fake devices (they are SBrick unless a test says otherwise).
/// </summary>
public static class TestIds
{
    public static string Of(string address, DeviceType type = DeviceType.SBrick) => $"{type}#{address}";
}

/// <summary>
/// Lookup that finds exactly one SBrick-like device (with the given profile) for every address.
/// </summary>
public sealed class FixedProfileLookup(IRawProfile? profile) : IRawProfileLookup
{
    public IReadOnlyList<AddressDevice> ForAddress(string address) => [new AddressDevice(TestIds.Of(address), profile)];
}

/// <summary>
/// Lookup like the real one: answers with every device of the harness that has the address.
/// </summary>
public sealed class DeviceListLookup(IEnumerable<Device> devices, IRawProfile? profile) : IRawProfileLookup
{
    public IReadOnlyList<AddressDevice> ForAddress(string address)
        => devices.Where(d => d.Address == address).Select(d => new AddressDevice(d.Id, profile)).ToList();
}

/// <summary>
/// Device that connects through the (gated) BLE service like a real BluetoothDevice and records its outputs.
/// </summary>
public enum TestMode
{
    Slow,
    Fast,
}

public sealed class ControlTestDevice : Device
{
    private readonly IBluetoothLEService _ble;
    private readonly int _channels;
    private readonly DeviceType _deviceType;
    private readonly bool _usesBle;
    private IBluetoothLEDevice? _bleDevice;

    internal ControlTestDevice(string address, IBluetoothLEService ble, int channels = 4, string name = "Hub", bool withSettings = false, IDeviceRepository? repository = null,
        DeviceType deviceType = DeviceType.SBrick, bool usesBle = true)
        : base(name, address, repository ?? new Mock<IDeviceRepository>().Object)
    {
        _ble = ble;
        _channels = channels;
        _deviceType = deviceType;
        _usesBle = usesBle;

        if (withSettings)
        {
            // Same registration path as a real device (MKH4): protected helper, no stored values.
            SetSettingValue<Percent>(MoveSpeed, null, "Motion", 62.5f);
            SetSettingValue<bool>(StallProtection, null, "Safety", true);
            SetSettingValue<TestMode>(Mode, null, "Motion", TestMode.Slow);
            SetSettingValue<double>(Factor, null, "Motion", 1.5);
        }
    }

    // Optional real advertising path (see UseAdvertiser): the same handler the virtual devices of the app use.
    private BrickController2.DeviceManagement.BluetoothAdvertisingDeviceHandler? _handler;
    private BrickController2.DeviceManagement.BluetoothAdvertisingDevice? _handlerKey;
    private readonly int[] _telegramValue = new int[1];
    private byte _telegramId;

    /// <summary>
    /// Sends the outputs of channel 0 the way a virtual advertising device does: through the real
    /// <c>BluetoothAdvertisingDeviceHandler</c> into <paramref name="advertiser"/> (for example a stream of the advertising shaper).
    /// The telegram is two bytes: <paramref name="id"/> and the absolute value of channel 0 in percent.
    /// </summary>
    internal void UseAdvertiser(IBluetoothLEAdvertiserDevice advertiser, byte id)
    {
        var service = new Mock<IBluetoothLEService>();
        service.Setup(x => x.CreateBluetoothLEAdvertiserDevice()).Returns(advertiser);
        _telegramId = id;
        _handler = new BrickController2.DeviceManagement.BluetoothAdvertisingDeviceHandler(
            service.Object,
            0xFFF0,
            (bool connect, out byte[] data) =>
            {
                data = [_telegramId, (byte)Volatile.Read(ref _telegramValue[0])];
                return true;
            },
            TimeSpan.FromHours(1));
        _handlerKey = new Mock<BrickController2.DeviceManagement.BluetoothAdvertisingDevice>("adv", Address, new Mock<IDeviceRepository>().Object, service.Object).Object;
    }

    public const string MoveSpeed = "TestMoveSpeed";
    public const string StallProtection = "TestStallProtection";
    public const string Mode = "TestMode";
    public const string Factor = "TestFactor";

    public List<(int Channel, float Value)> Outputs { get; } = [];

    public int? FailingChannel { get; set; }

    public bool FailAllWrites { get; set; }

    public bool Hang { get; set; }

    public DeviceConnectionResult Result { get; set; } = DeviceConnectionResult.Ok;

    public int ConnectCalls { get; private set; }

    public int DisconnectCalls { get; private set; }

    public Action<Device>? LostCallback { get; private set; }

    public IReadOnlyList<ChannelConfiguration> LastConfigs { get; private set; } = [];

    public bool ServoSupported { get; set; } = true;

    /// <summary>
    /// Runs just before the connect completes (simulates a switch or the server changing while the connect is in flight).
    /// </summary>
    public Action? BeforeConnectCompletes { get; set; }

    /// <summary>
    /// Thrown from ConnectAsync after the BLE link exists (a device that fails half way).
    /// </summary>
    public Exception? ThrowOnConnect { get; set; }

    public override DeviceType DeviceType => _deviceType;

    /// <summary>
    /// Whether the fake offers auto calibration / reset (the base class says no).
    /// </summary>
    public bool CalibrationSupported { get; set; } = true;

    /// <summary>
    /// Result of the fake auto calibration.
    /// </summary>
    public (bool Success, float BaseServoAngle) CalibrateResult { get; set; } = (true, 0f);

    /// <summary>
    /// Replaces the fake calibration call (a hang, a throw); receives the token the tool passed.
    /// </summary>
    public Func<CancellationToken, Task>? CalibrateBehavior { get; set; }

    /// <summary>
    /// Recorded calibration calls: ("auto"|"reset", channel, value, token).
    /// </summary>
    public List<(string Kind, int Channel, float Value, CancellationToken Token)> CalibrateCalls { get; } = [];

    public override bool CanAutoCalibrateOutput(int channel) => CalibrationSupported;

    public override bool CanResetOutput(int channel) => CalibrationSupported;

    public override async Task<(bool Success, float BaseServoAngle)> AutoCalibrateOutputAsync(int channel, CancellationToken token)
    {
        CalibrateCalls.Add(("auto", channel, 0f, token));
        if (CalibrateBehavior is not null)
        {
            await CalibrateBehavior(token);
        }

        return CalibrateResult;
    }

    public override async Task ResetOutputAsync(int channel, float value, CancellationToken token)
    {
        CalibrateCalls.Add(("reset", channel, value, token));
        if (CalibrateBehavior is not null)
        {
            await CalibrateBehavior(token);
        }
    }

    /// <summary>
    /// Thrown by <see cref="NumberOfChannels"/> when set (a device that breaks the stop sequence itself, outside any per-channel guard).
    /// </summary>
    public Exception? ThrowOnChannelCount { get; set; }

    public override int NumberOfChannels => ThrowOnChannelCount is { } failure ? throw failure : _channels;

    public override bool IsOutputTypeSupported(int channel, BrickController2.CreationManagement.ChannelOutputType outputType)
        => outputType == BrickController2.CreationManagement.ChannelOutputType.NormalMotor || ServoSupported;

    public override async Task<DeviceConnectionResult> ConnectAsync(bool reconnect, Action<Device> onDeviceDisconnected, IEnumerable<ChannelConfiguration> channelConfigurations,
        bool startOutputProcessing, bool requestDeviceInformation, CancellationToken token)
    {
        ConnectCalls++;
        LostCallback = onDeviceDisconnected;
        LastConfigs = channelConfigurations.ToList();
        Force(DeviceState.Connecting);
        try
        {
            // An advertising device (usesBle false) never asks the BLE service for a device, like MK6 / SCM8 in the app.
            if (_usesBle)
            {
                var ble = _bleDevice = await _ble.GetKnownDeviceAsync(Address);
                await ble!.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => onDeviceDisconnected(this), token);
            }

            if (_handler is not null)
            {
                await _handler.TryConnectAsync(_handlerKey!);
                await _handler.StartOutputTaskAsync(_handlerKey!);
            }

            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, token);
            }
        }
        catch (OperationCanceledException)
        {
            Force(DeviceState.Disconnected);
            return DeviceConnectionResult.Canceled;
        }

        if (ThrowOnConnect is not null)
        {
            throw ThrowOnConnect;
        }

        BeforeConnectCompletes?.Invoke();
        Force(Result == DeviceConnectionResult.Ok ? DeviceState.Connected : DeviceState.Disconnected);
        return Result;
    }

    /// <summary>
    /// Clock for <see cref="Timeline"/> (set by the harness).
    /// </summary>
    public Func<DateTimeOffset>? Now { get; set; }

    /// <summary>
    /// Everything the device was asked to do, in order, with the time of the fake clock: ("set", channel, value) and ("disconnect", -1, 0).
    /// </summary>
    public List<(DateTimeOffset Time, string Kind, int Channel, float Value)> Timeline { get; } = [];

    private void Record(string kind, int channel, float value)
    {
        lock (Timeline)
        {
            Timeline.Add((Now?.Invoke() ?? default, kind, channel, value));
        }
    }

    public override async Task DisconnectAsync()
    {
        Record("disconnect", -1, 0F);
        DisconnectCalls++;
        Force(DeviceState.Disconnecting);
        if (_handler is not null)
        {
            await _handler.StopOutputTaskAsync(_handlerKey!);
        }

        if (_bleDevice is not null)
        {
            await _bleDevice.DisconnectAsync();
        }

        Force(DeviceState.Disconnected);
    }

    /// <summary>
    /// Runs inside <see cref="SetOutput"/> (once per assignment) to interleave other work deterministically.
    /// </summary>
    public Action? OnSetOutput { get; set; }

    public override void SetOutput(int channel, float value)
    {
        OnSetOutput?.Invoke();

        if (FailAllWrites || channel == FailingChannel)
        {
            throw new InvalidOperationException("channel failure");
        }

        Record("set", channel, value);
        lock (Outputs)
        {
            Outputs.Add((channel, value));
        }

        if (_handler is not null && channel == 0)
        {
            Volatile.Write(ref _telegramValue[0], (int)Math.Round(Math.Abs(value) * 100));
            _handler.NotifyDataChanged();
        }
    }

    public (int Channel, float Value)[] OutputSnapshot()
    {
        lock (Outputs)
        {
            return [.. Outputs];
        }
    }

    /// <summary>
    /// Sets the state; the base class raises PropertyChanged through the MAUI main thread, which throws without subscribers' context.
    /// </summary>
    public void Force(DeviceState state)
    {
        try
        {
            DeviceState = state;
        }
        catch (Exception)
        {
            // the field is assigned before the notification throws
        }
    }
}

public sealed class FakeControlSettings : IMcpControlSettings
{
    private bool _control;
    private bool _raw;

    public event EventHandler? Changed;

    public bool AllowControl
    {
        get => _control;
        set
        {
            _control = value;
            if (!value)
            {
                _raw = false;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool AllowRaw
    {
        get => _raw;
        set
        {
            _raw = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>
/// UI dispatcher fake: runs inline, can be made unavailable (throws) or blocked (never completes).
/// </summary>
public sealed class FakeDispatcher : IUiDispatcher
{
    public bool Unavailable { get; set; }

    public bool Blocked { get; set; }

    public int Calls { get; private set; }

    public async Task InvokeAsync(Func<Task> action, TimeSpan dispatchTimeout, CancellationToken token)
    {
        Calls++;
        if (Unavailable)
        {
            throw new UiDispatchTimeoutException();
        }

        if (Blocked)
        {
            await new TaskCompletionSource().Task.WaitAsync(token);
        }

        await action();
    }
}

public sealed class FakeProbe : IUiUsageProbe
{
    public HashSet<string>? InUse { get; set; } = [];

    public bool Throws { get; set; }

    public bool IsAvailable => true;

    /// <summary>
    /// The creations and sequences the pages "have open" (default: none).
    /// </summary>
    public UiOpenItems Open { get; set; } = UiOpenItems.None;

    /// <summary>
    /// When true, reading the open items throws (a probe that cannot read the page stack).
    /// </summary>
    public bool OpenThrows { get; set; }

    public Task<IReadOnlySet<string>?> GetDeviceIdsInUseAsync(CancellationToken token)
        => Throws ? throw new InvalidOperationException("probe failed") : Task.FromResult<IReadOnlySet<string>?>(InUse);

    public Task<UiOpenItems> GetOpenItemsAsync(CancellationToken token)
        => OpenThrows ? throw new InvalidOperationException("probe failed") : Task.FromResult(Open);
}

/// <summary>
/// Page stack fake: a list of pages (top first, the last one is the start page). Popping removes the top page and runs the
/// cleanup callback like MAUI's disappearing; failures can be injected.
/// </summary>
public sealed class FakeNavigator : IUiNavigator
{
    /// <summary>
    /// The stack, top first; the last entry is the start page.
    /// </summary>
    public List<UiPage> Stack { get; } = [new UiPage("devices", "DeviceListPageViewModel", false, 0)];

    /// <summary>
    /// Names of the closed pages in order (each page's cleanup ran once per entry).
    /// </summary>
    public List<string> Cleanups { get; } = [];

    /// <summary>
    /// Every request that reached <see cref="OpenAsync"/>.
    /// </summary>
    public List<OpenPageRequest> Opened { get; } = [];

    /// <summary>
    /// Number of calls that changed or read the stack.
    /// </summary>
    public int Calls { get; private set; }

    /// <summary>
    /// Runs when a page is closed (the page's OnDisappearing cleanup).
    /// </summary>
    public Action<UiPage>? OnClosed { get; set; }

    /// <summary>
    /// The nth pop (1-based) throws.
    /// </summary>
    public int? ThrowOnPop { get; set; }

    /// <summary>
    /// OpenAsync throws this (view model constructor failure).
    /// </summary>
    public Exception? ThrowOnOpen { get; set; }

    /// <summary>
    /// GetPages throws (no window page).
    /// </summary>
    public bool NoWindow { get; set; }

    private int _pops;

    /// <summary>
    /// Puts pages on top of the start page (the last argument is the new top).
    /// </summary>
    public void Push(params UiPage[] pages)
    {
        foreach (var page in pages)
        {
            Stack.Insert(0, page);
        }
    }

    public IReadOnlyList<UiPage> GetPages()
    {
        Calls++;
        return NoWindow ? throw new InvalidOperationException("The app has no window page.") : Stack.Select((p, i) => p with { Index = i }).ToList();
    }

    public Task CloseTopAsync(IList<UiPage> closed)
    {
        Calls++;
        if (Stack.Count > 1)
        {
            Pop(closed);
        }

        return Task.CompletedTask;
    }

    public Task CloseToRootAsync(IList<UiPage> closed)
    {
        Calls++;
        while (Stack.Count > 1)
        {
            Pop(closed);
        }

        return Task.CompletedTask;
    }

    public Task OpenAsync(OpenPageRequest request)
    {
        Calls++;
        if (ThrowOnOpen is not null)
        {
            throw ThrowOnOpen;
        }

        Opened.Add(request);
        Stack.Insert(0, new UiPage(request.Kind.ToString(), request.Kind + "PageViewModel", false, 0));
        return Task.CompletedTask;
    }

    private void Pop(IList<UiPage> closed)
    {
        if (++_pops == ThrowOnPop)
        {
            throw new InvalidOperationException("pop failed");
        }

        var top = Stack[0];
        Stack.RemoveAt(0);
        Cleanups.Add(top.Page);
        OnClosed?.Invoke(top);
        closed.Add(top);
    }
}

public sealed class FakeBackground : IBackgroundService
{
    public event EventHandler<EventArgs>? ApplicationSleepEvent;

    public event EventHandler<EventArgs>? ApplicationResumeEvent;

    public void Sleep() => ApplicationSleepEvent?.Invoke(this, EventArgs.Empty);

    public void Resume() => ApplicationResumeEvent?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// The whole control stack wired with fakes (no Autofac, no UI).
/// </summary>
public sealed class ControlHarness : IDisposable
{
    public ControlHarness(bool control = true, bool raw = true)
    {
        State = new McpRuntimeState(Clock) { CaptureEnabled = true };
        Trace = new TraceBuffer(State, Clock, 500);
        Traffic = new BleTrafficBuffer(State, Clock, 500);
        Audit = new ControlAudit(Trace);
        Settings = new FakeControlSettings { AllowControl = control };
        Settings.AllowRaw = raw;
        DeviceManager.SetupGet(m => m.Devices).Returns(Devices);
        DeviceManager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(true);
        DeviceManager.Setup(m => m.DeleteDeviceAsync(It.IsAny<Device>())).Returns<Device>(d =>
        {
            Devices.Remove(d);
            return Task.CompletedTask;
        });
        ManualFactory.SetupGet(m => m.FactoryDataList).Returns(ManualData);
        DeviceManager.Setup(m => m.CreateDeviceAsync(It.IsAny<DeviceType>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>())).Returns<DeviceType, string, string, byte[]>((type, name, address, _) =>
        {
            CreateCalls.Add($"{type}#{address}:{name}");
            if (CreateFailure is not null)
            {
                throw CreateFailure;
            }

            // Like the real manager: only a supported type produces a device (SBrick stands for all), others create nothing.
            if (type == DeviceType.SBrick && !Devices.Any(d => d.Address == address))
            {
                AddDevice(address);
            }

            return Task.CompletedTask;
        });
        Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Running, "http://x", null));
        Leases = new OutputLeaseManager(Clock, Outputs, Audit);
        Raw = new RawSender(Registry, Audit, Clock);
        Advertiser = new RawAdvertiser(new Lazy<IBluetoothLEService>(() => Gated), Clock, Audit);
        Session = new ControlSession(Server.Object, Settings, new Lazy<IBackgroundService>(() => Background), Registry, Leases, Raw, Advertiser, Probe, Dispatcher, Audit, Clock);
        // Most tests use a clock that never moves on its own: without this a release shortly after a drive would wait forever.
        // ControlZeroHoldTests switches the real hold back on.
        Session.MinZeroHold = TimeSpan.Zero;
        Session.Start();
        Gate = new ControlGate(Settings, Audit);
        Gated = new GatedBluetoothLEService(Ble, Registry, new DeviceListLookup(Devices, new TwProfile()), Clock);
        Connect = new ConnectDeviceTool(Gate, DeviceManager.Object, Session, Registry, Audit, Clock);
        Disconnect = new DisconnectDeviceTool(Gate, DeviceManager.Object, Session, Clock);
        Guard = new CalibrationGuard();
        StateGuard = new DeviceStateGuard(Session, Leases, Raw, Guard);
        Management = new DeviceManagementGate();
        Set = new SetOutputTool(Gate, DeviceManager.Object, Session, Leases, Clock, Guard, new TransmitterCheck(DeviceManager.Object, Clock));
        SendRaw = new SendRawTool(Gate, DeviceManager.Object, Session, Raw, Leases, Traffic, Audit, Clock, Guard);
        AdvertiseRaw = new AdvertiseRawTool(Gate, DeviceManager.Object, Session, Advertiser, Traffic, Audit, Clock);
        SetSettings = new SetDeviceSettingsTool(Gate, DeviceManager.Object, Session, Audit, StateGuard);
        Calibrate = new CalibrateOutputTool(Gate, DeviceManager.Object, Session, Leases, Raw, Guard, Audit, Clock);
        Creations.SetupGet(c => c.Creations).Returns(CreationList);
        ScanDevices = new ScanDevicesTool(Gate, DeviceManager.Object, Session, Management, Advertiser, Audit, Clock);
        RenameDevice = new RenameDeviceTool(Gate, DeviceManager.Object, Session, Management, StateGuard, Audit);
        ListManual = new ListManualDevicesTool(Catalog);
        AddManual = new AddManualDevicesTool(Gate, DeviceManager.Object, Session, Management, Catalog, Audit);
        DeleteDevice = new DeleteDeviceTool(Gate, DeviceManager.Object, Session, Management, StateGuard, Leases, new Lazy<ICreationManager>(() => Creations.Object), Audit);
        GetUiState = new GetUiStateTool(Navigator, Session, Clock);
        Navigate = new NavigateTool(Gate, DeviceManager.Object, Session, Navigator, Creations.Object, Audit, Clock);
    }

    public ControlClock Clock { get; } = new();
    public McpRuntimeState State { get; }
    public TraceBuffer Trace { get; }
    public BleTrafficBuffer Traffic { get; }
    public ControlAudit Audit { get; }
    public OutputTracker Outputs { get; } = new();
    public FakeControlSettings Settings { get; }
    public FakeBleService Ble { get; } = new();
    public GatedBluetoothLEService Gated { get; }
    public ConnectionRegistry Registry { get; } = new();
    public Mock<IMcpServerService> Server { get; } = new();
    public FakeBackground Background { get; } = new();
    public FakeDispatcher Dispatcher { get; } = new();
    public FakeProbe Probe { get; } = new();
    public Mock<IDeviceManager> DeviceManager { get; } = new();
    public ObservableCollection<Device> Devices { get; } = [];
    public OutputLeaseManager Leases { get; }
    public RawSender Raw { get; }
    public RawAdvertiser Advertiser { get; }
    public ControlSession Session { get; }
    public ControlGate Gate { get; }
    public ConnectDeviceTool Connect { get; }
    public DisconnectDeviceTool Disconnect { get; }
    public SetOutputTool Set { get; }
    public SendRawTool SendRaw { get; }
    public AdvertiseRawTool AdvertiseRaw { get; }
    public SetDeviceSettingsTool SetSettings { get; }
    public CalibrationGuard Guard { get; }
    public CalibrateOutputTool Calibrate { get; }
    public DeviceStateGuard StateGuard { get; }
    public DeviceManagementGate Management { get; }
    public ScanDevicesTool ScanDevices { get; }
    public RenameDeviceTool RenameDevice { get; }
    public DeleteDeviceTool DeleteDevice { get; }
    public ListManualDevicesTool ListManual { get; }
    public AddManualDevicesTool AddManual { get; }
    public Mock<IManualDeviceManager> ManualFactory { get; } = new();
    public List<IDeviceFactoryData> ManualData { get; } = [];
    public List<string> CreateCalls { get; } = [];
    public Exception? CreateFailure { get; set; }
    private ManualDeviceCatalog Catalog => new(ManualFactory.Object, DeviceManager.Object);
    public FakeNavigator Navigator { get; } = new();
    public Mock<ICreationManager> Creations { get; } = new();
    public ObservableCollection<Creation> CreationList { get; } = [];
    public GetUiStateTool GetUiState { get; }
    public NavigateTool Navigate { get; }

    internal ControlTestDevice AddDevice(string address = "AA", int channels = 4, DeviceState state = DeviceState.Disconnected, bool withSettings = false, IDeviceRepository? repository = null,
        DeviceType deviceType = DeviceType.SBrick, bool usesBle = true)
    {
        var device = new ControlTestDevice(address, Gated, channels, withSettings: withSettings, repository: repository, deviceType: deviceType, usesBle: usesBle)
        {
            Now = () => Clock.GetUtcNow(),
        };
        device.Force(state);
        Devices.Add(device);
        return device;
    }

    /// <summary>
    /// A device that MCP connected through the tool.
    /// </summary>
    public async Task<ControlTestDevice> ConnectedByMcpAsync(string address = "AA", string? channelsJson = null, bool withSettings = false)
    {
        var device = AddDevice(address, withSettings: withSettings);
        await Run(Connect, channelsJson is null ? $$"""{"deviceId":"{{device.Id}}"}""" : $$"""{"deviceId":"{{device.Id}}","channels":{{channelsJson}}}""");
        return device;
    }

    /// <summary>
    /// A device connected by the app itself (a page): plain ConnectAsync without the MCP marker.
    /// </summary>
    public async Task<ControlTestDevice> ConnectedByAppAsync(string address = "BB")
    {
        var device = AddDevice(address);
        await device.ConnectAsync(false, _ => { }, [], true, true, CancellationToken.None);
        return device;
    }

    public static ToolArguments Args(string json) => new(JsonNode.Parse(json)!.AsObject());

    public static Task<JsonObject> Run(IMcpTool tool, string json = "{}") => tool.ExecuteAsync(Args(json), CancellationToken.None);

    /// <summary>
    /// Runs a tool and returns the error text (the stable code is its first token).
    /// </summary>
    public static async Task<string> Fail(IMcpTool tool, string json)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Run(tool, json));
        return ex is McpToolException ? ex.Message : $"ARG:{ex.Message}";
    }

    /// <summary>
    /// Advances the fake clock in small steps until the task completes (drives retry delays and timers). The loop only ends
    /// by completion or after 10 s of real time, never after a fixed number of steps: the code under test may reach its
    /// timer later than the pump started, and a pump that gave up early would leave it waiting for a clock nobody moves.
    /// </summary>
    public async Task Pump(Task task, int stepMs = 5)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            Clock.Advance(TimeSpan.FromMilliseconds(stepMs));
            await Task.Yield();
        }

        await task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Slower than <see cref="Pump"/> (a real millisecond per step), use it where a test waits for work on other threads.
    /// Advances the fake clock in small steps until the condition holds or 10 s of real time passed. Every step waits a real
    /// millisecond, so code under test that runs on other threads (stop paths, retries) can react before the clock moves
    /// on. The condition is not asserted: callers assert their own expectation afterwards.
    /// </summary>
    public async Task PumpUntil(Func<bool> condition, int stepMs = 5)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            Clock.Advance(TimeSpan.FromMilliseconds(stepMs));
            await Task.Delay(1);
        }
    }

    /// <summary>
    /// Like <see cref="Pump"/> but with a real millisecond per step (see <see cref="PumpUntil"/>): for tasks that wait on work of
    /// other threads, e.g. a raw stop that must reach its write before the fake clock runs through its waits.
    /// </summary>
    public async Task PumpWithRealTime(Task task, int stepMs = 5)
    {
        await PumpUntil(() => task.IsCompleted, stepMs);
        await task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public void Dispose()
    {
        // The dispose of the session would block on a fake clock that nobody advances any more.
        Session.MinZeroHold = TimeSpan.Zero;
        Session.Dispose();
        Advertiser.Dispose();
        Leases.Dispose();
    }
}
