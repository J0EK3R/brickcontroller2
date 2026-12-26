// Test doubles for the device release tests: a fake clock with firing timers and fake devices that record every call in order.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.BluetoothLE;
using Moq;

namespace BrickController2.Tests.UI.Helpers;

/// <summary>
/// Clock that only moves when the test advances it; timers (Task.Delay) fire when the due time is reached.
/// </summary>
internal sealed class FakeClock : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private long _nowMs;

    public override long TimestampFrequency => 1000;

    public override long GetTimestamp() => Interlocked.Read(ref _nowMs);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// Number of timers that are still waiting (a pending hold).
    /// </summary>
    public int PendingTimers
    {
        get { lock (_lock) { return _timers.Count; } }
    }

    /// <summary>
    /// Moves the clock and fires the timers that became due.
    /// </summary>
    public void Advance(TimeSpan by)
    {
        List<FakeTimer> due;
        lock (_lock)
        {
            _nowMs += (long)by.TotalMilliseconds;
            due = _timers.FindAll(t => t.DueMs <= _nowMs);
            _timers.RemoveAll(t => t.DueMs <= _nowMs);
        }
        due.ForEach(t => t.Fire());
    }

    /// <summary>
    /// Waits (real time, bounded) until a hold is pending.
    /// </summary>
    public async Task WaitForTimerAsync()
    {
        for (var i = 0; i < 500 && PendingTimers == 0; i++)
        {
            await Task.Delay(10);
        }
    }

    private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long DueMs { get; private set; } = long.MaxValue;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                clock._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    DueMs = clock._nowMs + (long)dueTime.TotalMilliseconds;
                    clock._timers.Add(this);
                }
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (clock._lock) { clock._timers.Remove(this); }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Shared call log of a fake device ("set 0 0", "disconnect", ...), in call order.
/// </summary>
internal sealed class CallLog
{
    private readonly List<string> _entries = [];

    public void Add(string entry)
    {
        lock (_entries) { _entries.Add(entry); }
    }

    public void Clear()
    {
        lock (_entries) { _entries.Clear(); }
    }

    public List<string> Entries
    {
        get { lock (_entries) { return [.. _entries]; } }
    }
}

/// <summary>
/// Behaviour shared by both fake devices.
/// </summary>
internal sealed class FakeBehavior
{
    public CallLog Log { get; } = new();
    public int Channels { get; init; } = 4;
    public string Address { get; init; } = "00:01";
    public int? ThrowOnChannel { get; set; }
    // when set, DisconnectAsync enters the Disconnecting state and waits for the gate
    public TaskCompletionSource? DisconnectGate { get; set; }
}

/// <summary>
/// Plain (GATT-like) device: no advertising.
/// </summary>
internal sealed class FakeGattDevice : Device
{
    private readonly FakeBehavior _b;

    public FakeGattDevice(FakeBehavior behavior) : base("gatt", behavior.Address, Mock.Of<IDeviceRepository>()) => _b = behavior;

    public override DeviceType DeviceType => DeviceType.Unknown;
    public override int NumberOfChannels => _b.Channels;

    public void SetState(DeviceState state) => FakeDeviceState.Set(this, state, s => DeviceState = s);

    public override Task<DeviceConnectionResult> ConnectAsync(bool reconnect, Action<Device> onDeviceDisconnected, IEnumerable<ChannelConfiguration> channelConfigurations, bool startOutputProcessing, bool requestDeviceInformation, CancellationToken token)
    {
        _b.Log.Add("connect");
        SetState(DeviceState.Connected);
        return Task.FromResult(DeviceConnectionResult.Ok);
    }

    public override async Task DisconnectAsync()
    {
        _b.Log.Add("disconnect");
        SetState(DeviceState.Disconnecting);
        if (_b.DisconnectGate is { } gate) { await gate.Task; }
        SetState(DeviceState.Disconnected);
    }

    public override void SetOutput(int channel, float value)
    {
        _b.Log.Add($"set {channel} {value}");
        if (_b.ThrowOnChannel == channel) { throw new InvalidOperationException("boom"); }
    }
}

/// <summary>
/// Advertising device (the type the release hold looks for).
/// </summary>
internal sealed class FakeAdvertisingDevice : BluetoothAdvertisingDevice
{
    private readonly FakeBehavior _b;

    public FakeAdvertisingDevice(FakeBehavior behavior) : base("adv", behavior.Address, Mock.Of<IDeviceRepository>(), Mock.Of<IBluetoothLEService>()) => _b = behavior;

    public override DeviceType DeviceType => DeviceType.Unknown;
    public override int NumberOfChannels => _b.Channels;
    protected override ushort ManufacturerId => 0;

    public void SetState(DeviceState state) => FakeDeviceState.Set(this, state, s => DeviceState = s);

    public override Task<DeviceConnectionResult> ConnectAsync(bool reconnect, Action<Device> onDeviceDisconnected, IEnumerable<ChannelConfiguration> channelConfigurations, bool startOutputProcessing, bool requestDeviceInformation, CancellationToken token)
    {
        _b.Log.Add("connect");
        SetState(DeviceState.Connected);
        return Task.FromResult(DeviceConnectionResult.Ok);
    }

    public override async Task DisconnectAsync()
    {
        _b.Log.Add("disconnect");
        SetState(DeviceState.Disconnecting);
        if (_b.DisconnectGate is { } gate) { await gate.Task; }
        SetState(DeviceState.Disconnected);
    }

    public override void SetOutput(int channel, float value)
    {
        _b.Log.Add($"set {channel} {value}");
        if (_b.ThrowOnChannel == channel) { throw new InvalidOperationException("boom"); }
    }

    protected override void InitDevice() { }
    protected override void DisconnectDevice() { }
    protected override BluetoothAdvertisingDeviceHandler GetBluetoothAdvertisingDeviceHandler() => null!;
}

/// <summary>
/// The base setter raises PropertyChanged through the MAUI main thread, which does not exist in unit tests.
/// The field is assigned before it throws, so the exception is ignored.
/// </summary>
internal static class FakeDeviceState
{
    public static void Set(Device device, DeviceState state, Action<DeviceState> assign)
    {
        try { assign(state); }
        catch (Exception) { /* no MAUI main thread in unit tests, the state is already stored */ }
    }
}
