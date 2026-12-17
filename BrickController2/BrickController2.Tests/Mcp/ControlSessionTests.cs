using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Hosting;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Emergency stop triggers, takeover by a page and connection loss. Stops must work with a blocked UI thread.
/// </summary>
public class ControlSessionTests : IDisposable
{
    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    private async Task<ControlTestDevice> DrivingDeviceAsync(string address = "AA")
    {
        var device = await _h.ConnectedByMcpAsync(address);
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.5},{"channel":2,"value":-0.5}],"ttlMs":10000}""");
        return device;
    }

    private static void AssertAllZero(ControlTestDevice device)
        => device.OutputSnapshot().TakeLast(device.NumberOfChannels).Select(o => o.Value).Should().OnlyContain(v => v == 0F);

    [Fact]
    public async Task EmergencyStop_ZeroesAllChannelsOfOwnedDevicesAndDropsLeases_WithABlockedUi()
    {
        var device = await DrivingDeviceAsync();
        _h.Dispatcher.Blocked = true;

        var dropped = _h.Session.EmergencyStop("test");

        dropped.Should().Be(2);
        AssertAllZero(device);
        _h.Leases.LeaseCount.Should().Be(0);
        _h.Dispatcher.Calls.Should().Be(1, "only the connect used the dispatcher");
    }

    [Fact]
    public async Task EmergencyStop_OneFailingChannelDoesNotStopTheOthers()
    {
        var device = await DrivingDeviceAsync();
        device.FailingChannel = 1;

        _h.Session.EmergencyStop("test");

        device.OutputSnapshot().TakeLast(3).Select(o => o.Channel).Should().Equal(0, 2, 3);
    }

    [Fact]
    public async Task ServerStop_StopsAndReleasesOwnedDevices()
    {
        var device = await DrivingDeviceAsync();
        _h.Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));

        _h.Server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        await WaitFor(() => device.DeviceState == DeviceState.Disconnected);

        AssertAllZero(device);
        _h.Leases.LeaseCount.Should().Be(0);
        device.DisconnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task ServerRunning_DoesNotStopAnything()
    {
        var device = await DrivingDeviceAsync();

        _h.Server.Raise(s => s.StatusChanged += null, EventArgs.Empty);

        _h.Leases.LeaseCount.Should().Be(2);
        device.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task ControlSwitchedOff_StopsAndDisconnects()
    {
        var device = await DrivingDeviceAsync();

        _h.Settings.AllowControl = false;
        await WaitFor(() => device.DeviceState == DeviceState.Disconnected);

        AssertAllZero(device);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task RawSwitchedOff_EndsRawHoldsButLeavesLeasesAlone()
    {
        var device = await DrivingDeviceAsync();
        _h.Leases.ArmRawHold(device, 5000, _ => { });

        _h.Settings.AllowRaw = false;
        await Task.Yield();

        _h.Leases.HoldCount.Should().Be(0);
        _h.Leases.LeaseCount.Should().Be(2);
        device.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task ApplicationSleep_StopsWithoutDisconnect()
    {
        var device = await DrivingDeviceAsync();

        _h.Background.Sleep();

        AssertAllZero(device);
        device.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task Dispose_StopsSynchronously()
    {
        var device = await DrivingDeviceAsync();
        _h.Dispatcher.Blocked = true;

        _h.Session.Dispose();

        AssertAllZero(device);
        device.DisconnectCalls.Should().Be(0, "dispose only stops, it does not wait for a disconnect");
    }

    [Fact]
    public async Task Watchdog_ALostConnectionDropsLeasesWithoutWriting()
    {
        var device = await DrivingDeviceAsync();
        var writes = device.OutputSnapshot().Length;
        device.Force(DeviceState.Disconnected);

        await _h.Session.TickAsync();

        device.OutputSnapshot().Should().HaveCount(writes);
        _h.Leases.LeaseCount.Should().Be(0);
        _h.Session.GetOwned(device).Should().BeNull();
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task Watchdog_TheDevicesLostCallbackDropsTheBookkeeping()
    {
        var device = await DrivingDeviceAsync();

        device.LostCallback!(device);

        _h.Leases.LeaseCount.Should().Be(0);
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task Watchdog_APageThatTakesTheDeviceOverMakesMcpStopAndReleaseIt()
    {
        var device = await DrivingDeviceAsync();
        _h.Probe.InUse = [device.Id];

        await _h.Session.TickAsync();

        AssertAllZero(device);
        device.DeviceState.Should().Be(DeviceState.Disconnected);
        _h.Leases.LeaseCount.Should().Be(0);
        _h.Session.GetOwned(device).Should().BeNull();
        (await ControlHarness.Fail(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.1}""")).Should().StartWith("not_connected");
    }

    [Fact]
    public async Task Watchdog_ProbeFailureOrUnknownAnswerCountsAsNothingInUse()
    {
        var device = await DrivingDeviceAsync();
        _h.Probe.Throws = true;
        await _h.Session.TickAsync();
        _h.Probe.Throws = false;
        _h.Probe.InUse = null;
        await _h.Session.TickAsync();

        device.DisconnectCalls.Should().Be(0);
        _h.Leases.LeaseCount.Should().Be(2);
    }

    [Fact]
    public async Task Watchdog_TimerTicksEveryHalfSecondWhileMcpOwnsAConnectionAndStopsWithTheLast()
    {
        var device = await DrivingDeviceAsync();
        _h.Clock.ActiveTimers.Should().BeGreaterThanOrEqualTo(2, "lease timer and watchdog timer");

        device.Force(DeviceState.Disconnected);
        _h.Clock.Advance(Ms(600));
        await WaitFor(() => _h.Registry.McpEntries().Count == 0);
        await _h.Session.TickAsync();

        _h.Clock.ActiveTimers.Should().Be(0);
    }

    [Fact]
    public async Task Release_WithAnUnavailableUi_StillStopsTheOutputs()
    {
        var device = await DrivingDeviceAsync();
        _h.Dispatcher.Unavailable = true;

        var outcome = await _h.Session.ReleaseAsync(device, "test", Ms(1000), default);

        outcome.UiUnavailable.Should().BeTrue();
        AssertAllZero(device);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task ExpiryFailure_DisconnectsTheDevice()
    {
        var device = await _h.ConnectedByMcpAsync();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.5,"ttlMs":100}""");
        device.FailAllWrites = true;

        _h.Clock.Advance(Ms(400));
        await WaitFor(() => device.DisconnectCalls == 1);

        device.DisconnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task DevicesInUse_ReadsTheProbeAndSurvivesItsFailure()
    {
        _h.Probe.InUse = ["x"];
        (await _h.Session.DevicesInUseAsync(default)).Should().Contain("x");

        _h.Probe.Throws = true;
        (await _h.Session.DevicesInUseAsync(default)).Should().BeEmpty();
    }

    // Waits (yielding, no sleeping) for a background continuation.
    private static async Task WaitFor(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Yield();
        }

        condition().Should().BeTrue();
    }
}
