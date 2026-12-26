// The zero telegram of a stop must be on air before an advertising device is disconnected: every MCP path that zeroes a device and
// then disconnects it keeps the device connected for a bounded hold. All timing runs on the fake clock (no sleeps); the real shared
// advertising code is only used by the characterisation tests at the end.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.JieStar;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Hosting;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Release paths of the control session with the zero hold switched on, plus the lease manager's hold clock.
/// </summary>
public class ControlZeroHoldTests : IDisposable
{
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Cap = TimeSpan.FromMilliseconds(1500);
    private readonly ControlHarness _h = new();

    public ControlZeroHoldTests()
    {
        // The harness switches the hold off for the other tests; here it is the subject.
        _h.Session.MinZeroHold = Hold;
        _h.Session.MaxZeroHold = Cap;
    }

    public void Dispose() => _h.Dispose();

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    // Connects devices through MCP and drives channels 0 and 2 of each (leases are long, nothing expires on its own).
    private async Task<List<ControlTestDevice>> DriveAsync(int count)
    {
        var devices = new List<ControlTestDevice>();
        for (var i = 0; i < count; i++)
        {
            var device = await _h.ConnectedByMcpAsync($"A{i}");
            await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.5},{"channel":2,"value":-0.5}],"ttlMs":10000}""");
            devices.Add(device);
        }

        return devices;
    }

    // Moves the fake clock in small steps until the condition holds (the code under test reaches its timers on other threads).
    private async Task PumpUntil(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            _h.Clock.Advance(Ms(5));

            // A real millisecond per step gives the code under test (other threads) time to react before the clock moves on.
            await Task.Delay(1);
        }

        condition().Should().BeTrue("the release must finish once the fake clock passed the hold");
    }

    private static DateTimeOffset DisconnectTime(ControlTestDevice device)
    {
        lock (device.Timeline)
        {
            return device.Timeline.Single(t => t.Kind == "disconnect").Time;
        }
    }

    // The last value handed to every channel before the disconnect is zero, and it was handed over at the time of the stop.
    private static void AssertZeroWasLast(ControlTestDevice device, DateTimeOffset stopTime)
    {
        List<(DateTimeOffset Time, string Kind, int Channel, float Value)> sets;
        lock (device.Timeline)
        {
            sets = device.Timeline.TakeWhile(t => t.Kind != "disconnect").Where(t => t.Kind == "set").ToList();
        }

        for (var channel = 0; channel < device.NumberOfChannels; channel++)
        {
            var last = sets.Last(s => s.Channel == channel);
            last.Value.Should().Be(0F, $"channel {channel} of {device.Id} must be zero before the disconnect");
            last.Time.Should().BeOnOrBefore(stopTime, "the zero is written at once, only the disconnect waits");
        }
    }

    // The device disconnected between the minimum hold and the maximum hold after the stop.
    private static void AssertHeld(ControlTestDevice device, DateTimeOffset stopTime)
    {
        (DisconnectTime(device) - stopTime).Should().BeGreaterThanOrEqualTo(Hold).And.BeLessThanOrEqualTo(Cap);
        AssertZeroWasLast(device, stopTime);
    }

    [Fact]
    public async Task ControlSwitchedOff_ThreeDrivenDevices_AllZeroedAtOnce_DisconnectedTogetherAfterOneHold()
    {
        var devices = await DriveAsync(3);
        var stop = _h.Clock.GetUtcNow();

        _h.Settings.AllowControl = false;
        await PumpUntil(() => devices.All(d => d.DisconnectCalls == 1));

        devices.ForEach(d => AssertHeld(d, stop));
        (_h.Clock.GetUtcNow() - stop).Should().BeLessThan(Hold + Ms(50), "one hold in total, not one per device");
    }

    [Fact]
    public async Task ServerStopped_KeepsTheDevicesConnectedUntilTheZeroHadTime()
    {
        var devices = await DriveAsync(2);
        var stop = _h.Clock.GetUtcNow();
        _h.Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));

        _h.Server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        await PumpUntil(() => devices.All(d => d.DisconnectCalls == 1));

        devices.ForEach(d => AssertHeld(d, stop));
    }

    [Fact]
    public async Task DisconnectDeviceTool_KeepsTheDeviceConnectedUntilTheZeroHadTime()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();

        var call = ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");
        await PumpUntil(() => call.IsCompleted);

        (await call)["wasConnected"]!.GetValue<bool>().Should().BeTrue();
        AssertHeld(device, stop);
    }

    [Fact]
    public async Task TakeoverByAPage_KeepsTheDeviceConnectedUntilTheZeroHadTime()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();
        _h.Probe.InUse = [device.Id];

        var tick = _h.Session.TickAsync();
        await PumpUntil(() => tick.IsCompleted);

        AssertHeld(device, stop);
    }

    [Fact]
    public async Task LeaseExpiryFailure_KeepsTheDeviceConnectedUntilTheZeroHadTime()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();
        var raise = (Action<Device>)typeof(OutputLeaseManager).GetField("ExpiryFailed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_h.Leases)!;

        raise(device);
        await PumpUntil(() => device.DisconnectCalls == 1);

        AssertHeld(device, stop);
    }

    [Fact]
    public async Task RawStopFailure_KeepsTheDeviceConnectedUntilTheZeroHadTime()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();
        var raise = (Action<Device>)typeof(RawSender).GetField("StopFailed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_h.Raw)!;

        raise(device);
        await PumpUntil(() => device.DisconnectCalls == 1);

        AssertHeld(device, stop);
    }

    [Fact]
    public async Task Dispose_BlocksForTheRemainingHoldAndNotLonger()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();

        var dispose = Task.Run(_h.Session.Dispose);

        // The clock must not move before the dispose reached its wait (it runs on another thread): its audit line tells.
        while (!_h.Trace.Entries.ReadSince(0, 1000).Entries.Any(e => e.Item.Message.Contains("dispose waits")))
        {
            await Task.Yield();
        }

        await PumpUntil(() => dispose.IsCompleted);

        (_h.Clock.GetUtcNow() - stop).Should().BeGreaterThanOrEqualTo(Hold).And.BeLessThanOrEqualTo(Cap);
        AssertZeroWasLast(device, stop);
        device.DisconnectCalls.Should().Be(0, "dispose only stops and waits, it never disconnects");
    }

    [Fact]
    public async Task Dispose_OfAnIdleSession_DoesNotWait()
    {
        var device = (await DriveAsync(1)).Single();
        _h.Session.EmergencyStop("test");
        _h.Clock.Advance(Ms(600));

        var dispose = Task.Run(_h.Session.Dispose);

        // No clock movement at all: it must return on its own.
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));
        device.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task IdleDevice_IsReleasedWithoutWaiting()
    {
        var device = (await DriveAsync(1)).Single();
        _h.Session.EmergencyStop("test");
        _h.Clock.Advance(Ms(600));
        var now = _h.Clock.GetUtcNow();

        // The clock is never advanced: a release that waited would hang here.
        await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""").WaitAsync(TimeSpan.FromSeconds(10));

        DisconnectTime(device).Should().Be(now);
    }

    [Fact]
    public async Task PartlyElapsedHold_WaitsOnlyForTheRemainder()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();
        _h.Session.EmergencyStop("test");
        _h.Clock.Advance(Ms(300));

        var call = ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");
        await PumpUntil(() => call.IsCompleted);

        (DisconnectTime(device) - stop).Should().BeGreaterThanOrEqualTo(Hold).And.BeLessThan(Hold + Ms(20), "300 ms of the hold had passed already");
        AssertZeroWasLast(device, stop + Ms(300));
    }

    [Fact]
    public async Task SetOutputDuringTheHold_IsRefusedAndTheLastTelegramStaysZero()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();

        var call = ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");
        while (_h.Registry.Get(device.Id)?.Releasing != true)
        {
            await Task.Yield();
        }

        var refusal = await ControlHarness.Fail(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.9}""");
        await PumpUntil(() => call.IsCompleted);

        refusal.Should().NotBeNullOrEmpty();
        device.DeviceState.Should().Be(DeviceState.Disconnected);
        AssertHeld(device, stop);
    }

    [Fact]
    public async Task TheHold_IsCappedByMaxZeroHoldAndByHalfOfTheToolTimeout()
    {
        _h.Session.MinZeroHold = TimeSpan.FromSeconds(5);
        _h.Session.MaxZeroHold = Ms(200);
        var capped = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();
        var first = ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{capped.Id}}"}""");
        await PumpUntil(() => first.IsCompleted);
        (DisconnectTime(capped) - stop).Should().BeGreaterThanOrEqualTo(Ms(200)).And.BeLessThan(Ms(220));

        _h.Session.MaxZeroHold = TimeSpan.FromSeconds(5);
        var other = await _h.ConnectedByMcpAsync("B0");
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{other.Id}}","channel":0,"value":0.5,"ttlMs":10000}""");
        stop = _h.Clock.GetUtcNow();
        var second = ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{other.Id}}","timeoutMs":1000}""");
        await PumpUntil(() => second.IsCompleted);
        (DisconnectTime(other) - stop).Should().BeGreaterThanOrEqualTo(Ms(500)).And.BeLessThan(Ms(520), "half of a 1000 ms timeout");
    }

    [Fact]
    public async Task ALostLinkAndADeviceThatIsNotConnected_AreNotHeld()
    {
        var lost = (await DriveAsync(1)).Single();
        lost.Force(DeviceState.Disconnected);

        await _h.Session.TickAsync().WaitAsync(TimeSpan.FromSeconds(10));

        _h.Leases.RemainingZeroHold(lost, Hold).Should().Be(TimeSpan.Zero);
        lost.DisconnectCalls.Should().Be(0);
        _h.Registry.McpEntries().Should().BeEmpty();

        var released = _h.AddDevice("C0");
        await _h.Session.ReleaseAsync(released, "test", TimeSpan.FromSeconds(8), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task StopAllAndSleep_StayImmediateAndDoNotDisconnect()
    {
        var device = (await DriveAsync(1)).Single();
        var stop = _h.Clock.GetUtcNow();

        _h.Session.EmergencyStop("stop_all");
        _h.Background.Sleep();

        AssertZeroWasLast(device, stop);
        device.DisconnectCalls.Should().Be(0);
        _h.Clock.GetUtcNow().Should().Be(stop, "no wait inside the stop");
    }

    [Fact]
    public async Task LeaseManager_HoldClockStartsAtTheLastRealChange()
    {
        var device = (await DriveAsync(1)).Single();
        _h.Leases.RemainingZeroHold(device, Hold).Should().Be(Hold);

        _h.Clock.Advance(Ms(200));
        _h.Leases.Apply(device, 0, 0.5F, false, 10000);
        _h.Leases.RemainingZeroHold(device, Hold).Should().Be(Ms(300), "the same value again is not a change");

        _h.Clock.Advance(Ms(100));
        _h.Leases.Apply(device, 0, 0.7F, false, 10000);
        _h.Leases.RemainingZeroHold(device, Hold).Should().Be(Hold, "a new value restarts the clock");

        _h.Leases.ZeroDevice(device);
        _h.Clock.Advance(Ms(100));
        _h.Leases.ZeroDevice(device);
        _h.Leases.RemainingZeroHold(device, Hold).Should().Be(Ms(400), "a second zero is no change");

        _h.Clock.Advance(Ms(400));
        _h.Leases.RemainingZeroHold(device, Hold).Should().Be(TimeSpan.Zero);
        _h.Leases.RemainingZeroHold(_h.AddDevice("D0", state: DeviceState.Connected), Hold).Should().Be(TimeSpan.Zero, "never driven");
    }

    // --- Root cause, real shared code (read only): why the connection has to be held --------------------------------------------

    // A real SCM8 on the real advertising handler with a fake advertiser; returns the device and the advertiser.
    private static async Task<(JieStarSCM8 Device, FakeAdvertiser Advertiser)> RealScm8Async()
    {
        var ble = new FakeBleService();
        var platform = new Mock<IJieStarPlatformService>();
        byte[] payload;
        platform.Setup(p => p.TryGetRfPayload(It.IsAny<byte>(), It.IsAny<byte[]>(), out payload!))
            .Returns(new TryGetRf((byte _, byte[] raw, out byte[] result) =>
            {
                result = [.. raw];
                return true;
            }));
        var manager = new Mock<IJieStarDeviceManager>();
        manager.Setup(m => m.GetAppId()).Returns(new byte[] { 1, 2 });
        var device = new JieStarSCM8("SCM8", JieStarSCM8.Device1, new Mock<IDeviceRepository>().Object, ble, platform.Object, manager.Object);
        var result = await device.ConnectAsync(false, _ => { }, [], true, false, CancellationToken.None);
        result.Should().Be(DeviceConnectionResult.Ok);
        return (device, ble.Advertisers.Single());
    }

    private delegate bool TryGetRf(byte ctx, byte[] raw, out byte[] result);

    private static async Task<bool> WaitRealAsync(Func<bool> condition, TimeSpan limit)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < limit)
        {
            await Task.Delay(10);
        }

        return condition();
    }

    [Fact]
    public async Task SharedHandler_ADisconnectRightAfterTheZeroLosesTheZero_KnownLimitation()
    {
        var (device, advertiser) = await RealScm8Async();
        device.SetOutput(0, 0.5F);
        (await WaitRealAsync(() => advertiser.Calls.Count(c => c.StartsWith("update")) >= 1, TimeSpan.FromSeconds(5))).Should().BeTrue();
        var updates = advertiser.Calls.Count(c => c.StartsWith("update"));

        // The zero only marks the telegram and wakes the loop; the loop is in its 100 ms pause, the disconnect cancels it.
        device.SetOutput(0, 0F);
        await device.DisconnectAsync();

        advertiser.Calls.Count(c => c.StartsWith("update")).Should().Be(updates, "the zero was never handed to the advertiser (documents the bug; flip when the handler flushes on stop)");
    }

    [Fact]
    public async Task SharedHandler_AConnectionThatStaysUpHandsTheZeroOver()
    {
        var (device, advertiser) = await RealScm8Async();
        device.SetOutput(0, 0.5F);
        (await WaitRealAsync(() => advertiser.Calls.Count(c => c.StartsWith("update")) >= 1, TimeSpan.FromSeconds(5))).Should().BeTrue();
        var updates = advertiser.Calls.Count(c => c.StartsWith("update"));

        device.SetOutput(0, 0F);

        (await WaitRealAsync(() => advertiser.Calls.Count(c => c.StartsWith("update")) > updates, TimeSpan.FromSeconds(5))).Should().BeTrue("holding the connection is enough for the zero to reach the advertiser");
        await device.DisconnectAsync();
    }
}
