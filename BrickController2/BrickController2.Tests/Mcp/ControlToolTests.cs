using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Raw;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// connect_device, disconnect_device, set_output and the ownership rules.
/// </summary>
public class ControlToolTests : IDisposable
{
    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static string Id(ControlTestDevice d) => d.Id;

    [Fact]
    public async Task AllControlToolsFailWhileControlIsOff()
    {
        using var h = new ControlHarness(control: false, raw: false);
        var device = h.AddDevice();
        var json = $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.1,"ascii":"T00EW"}""";

        foreach (IMcpTool tool in new IMcpTool[] { h.Connect, h.Disconnect, h.Set, h.SendRaw })
        {
            (await ControlHarness.Fail(tool, json)).Should().StartWith("control_disabled");
        }

        device.ConnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task SendRawFailsWithRawDisabledWhileOnlyControlIsOn()
    {
        using var h = new ControlHarness(control: true, raw: false);
        var device = await h.ConnectedByMcpAsync();

        (await ControlHarness.Fail(h.SendRaw, $$"""{"deviceId":"{{device.Id}}","ascii":"T00EW"}""")).Should().StartWith("raw_disabled");
    }

    [Fact]
    public async Task Connect_ConnectsThroughTheUiAndRegistersTheConnectionAsMcpOwned()
    {
        var device = _h.AddDevice("AA");

        var json = await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":0},{"channel":1,"type":"servo","maxServoAngle":45,"servoBaseAngle":-10}]}""");

        json["deviceState"]!.GetValue<string>().Should().Be("Connected");
        json["owner"]!.GetValue<string>().Should().Be("mcp");
        json["alreadyConnected"]!.GetValue<bool>().Should().BeFalse();
        json["rawSupported"]!.GetValue<bool>().Should().BeTrue();
        json["numberOfChannels"]!.GetValue<int>().Should().Be(4);
        json["channels"]![1]!["type"]!.GetValue<string>().Should().Be("servo");
        json["channels"]![1]!["maxServoAngle"]!.GetValue<int>().Should().Be(45);
        _h.Registry.Get(TestIds.Of("AA"))!.Owner.Should().Be(ConnectionOwner.Mcp);
        _h.Session.GetOwned(device).Should().NotBeNull();
        device.LastConfigs.Should().HaveCount(2);
        device.LastConfigs[1].ChannelOutputType.Should().Be(ChannelOutputType.ServoMotor);
        device.LastConfigs[1].MaxServoAngle.Should().Be(45);
        device.LastConfigs[1].ServoBaseAngle.Should().Be(-10);
        _h.Dispatcher.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Connect_RepeatedCallIsIdempotentAndReportsIgnoredChannels()
    {
        var device = await _h.ConnectedByMcpAsync();

        var same = await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""");
        var other = await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"servo"}]}""");

        same["alreadyConnected"]!.GetValue<bool>().Should().BeTrue();
        same["channelsIgnored"].Should().BeNull();
        other["channelsIgnored"]!.GetValue<bool>().Should().BeTrue();
        device.ConnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task Connect_IsRefusedWhenAPageOrThePlayerUsesTheDevice()
    {
        var device = _h.AddDevice();
        _h.Probe.InUse = [device.Id];

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("device_in_use");

        device.ConnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task Connect_IsRefusedForAnAppOwnedConnection()
    {
        var device = await _h.ConnectedByAppAsync("BB");

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("device_in_use");

        _h.Registry.Get(TestIds.Of("BB"))!.Owner.Should().Be(ConnectionOwner.App);
        device.ConnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task Connect_IsRefusedWhileAnotherConnectIsInProgress()
    {
        var device = _h.AddDevice();
        device.Force(DeviceState.Connecting);

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("device_in_use");
    }

    [Fact]
    public async Task Connect_FailedConnectLeavesNoEntryAndReportsTheState()
    {
        var device = _h.AddDevice();
        device.Result = DeviceConnectionResult.Error;

        var error = await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""");

        error.Should().StartWith("connect_failed").And.Contain("Disconnected");
        _h.Registry.Get(TestIds.Of("AA")).Should().BeNull();
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task Connect_OwnTimeoutDisconnectsAgainAndReportsConnectTimeout()
    {
        var device = _h.AddDevice();
        device.Hang = true;

        var run = ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}","timeoutMs":3000}""");
        var ex = await Assert.ThrowsAsync<McpToolException>(() => _h.Pump(run, 100));

        ex.Message.Should().StartWith("connect_timeout");
        device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task Connect_CancelledRequestReportsCancelled()
    {
        var device = _h.AddDevice();
        device.Hang = true;
        using var cts = new CancellationTokenSource();

        var run = _h.Connect.ExecuteAsync(ControlHarness.Args($$"""{"deviceId":"{{device.Id}}"}"""), cts.Token);
        cts.Cancel();
        var ex = await Assert.ThrowsAsync<McpToolException>(() => run);

        ex.Message.Should().StartWith("cancelled");
    }

    [Fact]
    public async Task Connect_UnavailableUiIsReported()
    {
        var device = _h.AddDevice();
        _h.Dispatcher.Unavailable = true;

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("ui_unavailable");
        device.ConnectCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(181)]
    [InlineData(5000)]
    public async Task Connect_AboveTheDefaultLimitIsRefusedAndNamesTheLimit(int angle)
    {
        var device = _h.AddDevice("AA");

        var error = await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"servo","maxServoAngle":{{angle}}}]}""");

        error.Should().StartWith("ARG:").And.Contain("180").And.Contain("channel 1");
        device.ConnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task Connect_TheDefaultLimitStillAcceptsExactly180()
    {
        var device = _h.AddDevice("AA");

        var json = await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"servo","maxServoAngle":180}]}""");

        json["channels"]![0]!["maxServoAngle"]!.GetValue<int>().Should().Be(180);
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(360000)]
    public async Task Connect_AcceptsAnAngleUpToTheLimitOfTheDevice(int angle)
    {
        var device = _h.AddDevice("AA");
        device.MaxServoAngleLimit = 360000;

        var json = await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"servo","maxServoAngle":{{angle}}}]}""");

        json["channels"]![0]!["maxServoAngle"]!.GetValue<int>().Should().Be(angle);
        device.LastConfigs[0].MaxServoAngle.Should().Be(angle);
    }

    [Fact]
    public async Task Connect_AboveTheLimitOfTheDeviceIsRefusedAndNothingIsConnected()
    {
        var device = _h.AddDevice("AA");
        device.MaxServoAngleLimit = 360000;

        var error = await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"servo","maxServoAngle":360001}]}""");

        error.Should().StartWith("ARG:").And.Contain("360000");
        device.ConnectCalls.Should().Be(0);
        _h.Session.GetOwned(device).Should().BeNull();
    }

    [Fact]
    public async Task Connect_AMotorChannelStillRefusesMaxServoAngleWithALargeLimit()
    {
        var device = _h.AddDevice("AA");
        device.MaxServoAngleLimit = 360000;

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"motor","maxServoAngle":5000}]}""")).Should().StartWith("ARG:");
    }

    [Fact]
    public async Task Connect_TheBaseAngleKeepsItsRangeWithALargeLimit()
    {
        var device = _h.AddDevice("AA");
        device.MaxServoAngleLimit = 360000;

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"servo","maxServoAngle":5000,"servoBaseAngle":181}]}""")).Should().StartWith("ARG:");
    }

    [Fact]
    public async Task Connect_ARepeatedLargeAngleIsIdempotent()
    {
        var device = _h.AddDevice("AA");
        device.MaxServoAngleLimit = 360000;
        var args = $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":1,"type":"servo","maxServoAngle":5000}]}""";
        await ControlHarness.Run(_h.Connect, args);

        var second = await ControlHarness.Run(_h.Connect, args);

        second["alreadyConnected"]!.GetValue<bool>().Should().BeTrue();
        second.ContainsKey("channelsIgnored").Should().BeFalse();
    }

    [Fact]
    public void Connect_TheSchemaLeavesTheMaximumToTheDeviceAndDescribesTheRule()
    {
        var schema = _h.Connect.CreateInputSchema()["properties"]!["channels"]!["items"]!["properties"]!["maxServoAngle"]!;

        schema["maximum"]!.GetValue<long>().Should().Be(int.MaxValue);
        schema["description"]!.GetValue<string>().Should().Contain("limit").And.Contain("360000");
        _h.Connect.Description.Should().Contain("360000");
    }

    [Theory]
    [InlineData("""{"deviceId":"nope"}""", "unknown_device")]
    [InlineData("""{"deviceId":"SBrick#AA","channels":[{"channel":9}]}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","channels":[{"channel":1},{"channel":1}]}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","channels":[{"channel":1,"maxServoAngle":50}]}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","channels":[{"channel":1,"type":"stepper"}]}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","channels":[{"type":"motor"}]}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","channels":[{"channel":1,"type":"servo","maxServoAngle":181}]}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","timeoutMs":26000}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","timeoutMs":500}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","bogus":1}""", "ARG:")]
    [InlineData("""{"deviceId":"SBrick#AA","requestInfo":"yes"}""", "ARG:")]
    public async Task Connect_RejectsBadArgumentsWithoutTouchingTheDevice(string json, string expected)
    {
        var device = _h.AddDevice("AA");

        (await ControlHarness.Fail(_h.Connect, json)).Should().StartWith(expected);

        device.ConnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task Connect_ServoOnADeviceWithoutServoSupportIsAnArgumentError()
    {
        var device = _h.AddDevice();
        device.ServoSupported = false;

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}","channels":[{"channel":0,"type":"servo"}]}""")).Should().StartWith("ARG:");
    }

    [Fact]
    public async Task Disconnect_StopsChannelsDisconnectsAndIsIdempotent()
    {
        var device = await _h.ConnectedByMcpAsync();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.5,"ttlMs":5000}""");

        var json = await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");
        var again = await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");

        json["wasConnected"]!.GetValue<bool>().Should().BeTrue();
        json["deviceState"]!.GetValue<string>().Should().Be("Disconnected");
        json["stoppedChannels"]!.AsArray().Select(c => c!.GetValue<int>()).Should().Equal(0, 1, 2, 3);
        device.OutputSnapshot().TakeLast(4).Should().OnlyContain(o => o.Value == 0F);
        _h.Leases.LeaseCount.Should().Be(0);
        again["wasConnected"]!.GetValue<bool>().Should().BeFalse();
        device.DisconnectCalls.Should().Be(1);
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task Disconnect_CancelsAConnectThatIsRunning_EvenWhileTheDeviceIsDisconnectedBetweenAttempts()
    {
        var device = _h.AddDevice();
        device.Hang = true;
        var connect = ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}","timeoutMs":20000}""");
        await WaitUntilAsync(() => device.ConnectCalls == 1);
        // the pause between two attempts of a device (the MKH4 retries): the state is Disconnected while the connect still runs
        device.Force(DeviceState.Disconnected);

        var json = await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");

        json["wasConnected"]!.GetValue<bool>().Should().BeFalse();
        json["cancelledConnect"]!.GetValue<bool>().Should().BeTrue();
        var ex = await Assert.ThrowsAsync<McpToolException>(() => connect);
        ex.Message.Should().StartWith("cancelled");
        device.DeviceState.Should().Be(DeviceState.Disconnected);
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task Disconnect_WithoutARunningConnect_DoesNotReportACancelledConnect()
    {
        var device = _h.AddDevice();

        var json = await ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");

        json["wasConnected"]!.GetValue<bool>().Should().BeFalse();
        json.ContainsKey("cancelledConnect").Should().BeFalse();
    }

    // Lets the other flows run until the condition holds (real time bound, no fixed number of yields).
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(1);
        }

        condition().Should().BeTrue("the condition must hold within 10 s");
    }

    [Fact]
    public async Task Disconnect_IsRefusedForAnAppOwnedConnection()
    {
        var device = await _h.ConnectedByAppAsync("BB");

        (await ControlHarness.Fail(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("not_owned");

        device.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task Disconnect_TimeoutAndUnavailableUiAreReported()
    {
        var device = await _h.ConnectedByMcpAsync();
        _h.Dispatcher.Blocked = true;

        var run = ControlHarness.Run(_h.Disconnect, $$"""{"deviceId":"{{device.Id}}","timeoutMs":1000}""");
        var ex = await Assert.ThrowsAsync<McpToolException>(() => _h.Pump(run, 100));
        ex.Message.Should().StartWith("disconnect_timeout");

        _h.Dispatcher.Blocked = false;
        var other = await _h.ConnectedByMcpAsync("CC");
        _h.Dispatcher.Unavailable = true;
        (await ControlHarness.Fail(_h.Disconnect, $$"""{"deviceId":"{{other.Id}}"}""")).Should().StartWith("ui_unavailable");
        other.OutputSnapshot().TakeLast(4).Should().OnlyContain(o => o.Value == 0F, "outputs are stopped even without the UI");
    }

    [Fact]
    public async Task SetOutput_DrivesWithALeaseAndReportsIt()
    {
        var device = await _h.ConnectedByMcpAsync(channelsJson: """[{"channel":1,"type":"servo"}]""");

        var json = await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.3},{"channel":1,"value":0.5},{"channel":2,"value":0}],"ttlMs":1500}""");

        var applied = json["applied"]!.AsArray();
        applied[0]!["kind"]!.GetValue<string>().Should().Be("motor");
        applied[0]!["onExpiry"]!.GetValue<string>().Should().Be("zero");
        applied[0]!["ttlMs"]!.GetValue<int>().Should().Be(1500);
        applied[0]!["expiresAt"]!.GetValue<string>().Should().Be("2026-12-17T12:00:01.500Z");
        applied[1]!["kind"]!.GetValue<string>().Should().Be("servo");
        applied[1]!["onExpiry"]!.GetValue<string>().Should().Be("centre");
        applied[2]!["leased"]!.GetValue<bool>().Should().BeFalse();
        _h.Leases.LeaseCount.Should().Be(2);
        _h.Outputs.Get(device.Id).Should().Contain((0, 0.3F));
    }

    [Fact]
    public async Task SetOutput_MotorStopsByItself_ServoReturnsToCentre()
    {
        var device = await _h.ConnectedByMcpAsync(channelsJson: """[{"channel":1,"type":"servo"}]""");
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.3},{"channel":1,"value":0.5}],"ttlMs":1000}""");

        _h.Clock.Advance(TimeSpan.FromMilliseconds(1100));

        device.OutputSnapshot().TakeLast(2).Should().BeEquivalentTo([(0, 0F), (1, 0F)]);
    }

    [Fact]
    public async Task SetOutput_ClientSilenceStopsTheMotorAtTheLeaseEnd()
    {
        var device = await _h.ConnectedByMcpAsync();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3,"ttlMs":3000}""");

        _h.Clock.Advance(TimeSpan.FromMilliseconds(2900));
        device.OutputSnapshot().Last().Value.Should().Be(0.3F);
        _h.Clock.Advance(TimeSpan.FromMilliseconds(200));

        device.OutputSnapshot().Last().Should().Be((0, 0F));
    }

    [Theory]
    [InlineData("""{"deviceId":"SBrick#AA","channel":0,"value":1.5}""")]
    [InlineData("""{"deviceId":"SBrick#AA","channel":0,"value":0.5,"ttlMs":20000}""")]
    [InlineData("""{"deviceId":"SBrick#AA","channel":0,"value":0.5,"ttlMs":50}""")]
    [InlineData("""{"deviceId":"SBrick#AA","channel":4,"value":0.5}""")]
    [InlineData("""{"deviceId":"SBrick#AA","channel":0}""")]
    [InlineData("""{"deviceId":"SBrick#AA","value":0.5}""")]
    [InlineData("""{"deviceId":"SBrick#AA"}""")]
    [InlineData("""{"deviceId":"SBrick#AA","channel":0,"value":0.5,"outputs":[{"channel":1,"value":0.5}]}""")]
    [InlineData("""{"deviceId":"SBrick#AA","outputs":[{"channel":1,"value":0.5},{"channel":1,"value":0.1}]}""")]
    [InlineData("""{"deviceId":"SBrick#AA","outputs":[]}""")]
    [InlineData("""{"deviceId":"SBrick#AA","outputs":[{"channel":1}]}""")]
    [InlineData("""{"deviceId":"SBrick#AA","channel":0,"value":"0.5"}""")]
    [InlineData("""{"deviceId":"SBrick#AA","channel":0,"value":0.5,"extra":true}""")]
    public async Task SetOutput_BadArgumentsWriteNothing(string json)
    {
        var device = await _h.ConnectedByMcpAsync("AA");
        var writes = device.OutputSnapshot().Length;
        var traffic = _h.Ble.For("AA").Snapshot().Length;

        (await ControlHarness.Fail(_h.Set, json)).Should().StartWith("ARG:");

        device.OutputSnapshot().Should().HaveCount(writes);
        _h.Ble.For("AA").Snapshot().Should().HaveCount(traffic);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task SetOutput_NotConnectedNotOwnedAndUnknownDevice()
    {
        var idle = _h.AddDevice("AA");
        var app = await _h.ConnectedByAppAsync("BB");

        (await ControlHarness.Fail(_h.Set, $$"""{"deviceId":"{{idle.Id}}","channel":0,"value":0.5}""")).Should().StartWith("not_connected");
        (await ControlHarness.Fail(_h.Set, $$"""{"deviceId":"{{app.Id}}","channel":0,"value":0.5}""")).Should().StartWith("not_owned");
        (await ControlHarness.Fail(_h.Set, """{"deviceId":"x","channel":0,"value":0.5}""")).Should().StartWith("unknown_device");
        app.OutputSnapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task SetOutput_IsRateLimitedToTwentyCallsPerSecond()
    {
        var device = await _h.ConnectedByMcpAsync();
        var json = $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.1}""";

        for (var i = 0; i < 20; i++)
        {
            await ControlHarness.Run(_h.Set, json);
        }

        (await ControlHarness.Fail(_h.Set, json)).Should().StartWith("rate_limited").And.Contain("retryAfterMs");
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        await ControlHarness.Run(_h.Set, json);
    }

    [Fact]
    public async Task SetOutput_DeviceFailureListsTheAlreadyAppliedChannels()
    {
        var device = await _h.ConnectedByMcpAsync();
        device.FailingChannel = 2;

        var error = await ControlHarness.Fail(_h.Set, $$"""{"deviceId":"{{device.Id}}","outputs":[{"channel":0,"value":0.1},{"channel":2,"value":0.2}]}""");

        error.Should().StartWith("set_failed").And.Contain("[0]");
        _h.Leases.LeaseCount.Should().Be(1);
    }

    [Fact]
    public async Task SetOutput_ReplaceAndZeroSemantics()
    {
        var device = await _h.ConnectedByMcpAsync();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3,"ttlMs":3000}""");
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":-0.3,"ttlMs":1000}""");

        device.OutputSnapshot().Last().Should().Be((0, -0.3F));
        _h.Clock.Advance(TimeSpan.FromMilliseconds(1100));
        device.OutputSnapshot().Last().Should().Be((0, 0F));

        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3}""");
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0}""");
        device.OutputSnapshot().Last().Should().Be((0, 0F));
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task SetOutput_DoesNotNeedTheUiThread()
    {
        var device = await _h.ConnectedByMcpAsync();
        _h.Dispatcher.Blocked = true;

        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3,"ttlMs":100}""");
        _h.Clock.Advance(TimeSpan.FromMilliseconds(200));

        device.OutputSnapshot().Last().Should().Be((0, 0F));
    }

    [Fact]
    public async Task Connect_ControlSwitchedOffWhileConnecting_ReleasesTheDeviceAndFails()
    {
        var device = _h.AddDevice();
        device.BeforeConnectCompletes = () => _h.Settings.AllowControl = false;

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("control_disabled");

        device.DeviceState.Should().Be(DeviceState.Disconnected);
        device.DisconnectCalls.Should().Be(1);
        _h.Registry.McpEntries().Should().BeEmpty();
        _h.Session.GetOwned(device).Should().BeNull();
    }

    [Fact]
    public async Task Connect_ServerStoppedWhileConnecting_ReleasesTheDeviceAndFails()
    {
        var device = _h.AddDevice();
        device.BeforeConnectCompletes = () =>
        {
            _h.Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));
            _h.Server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        };

        (await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("control_disabled");

        device.DisconnectCalls.Should().Be(1);
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task Connect_ClientGoneRightAfterTheConnect_ReleasesTheDevice()
    {
        var device = _h.AddDevice();
        using var cts = new CancellationTokenSource();
        device.BeforeConnectCompletes = cts.Cancel;

        var ex = await Assert.ThrowsAsync<McpToolException>(() => _h.Connect.ExecuteAsync(ControlHarness.Args($$"""{"deviceId":"{{device.Id}}"}"""), cts.Token));

        ex.Message.Should().StartWith("cancelled");
        device.DisconnectCalls.Should().Be(1);
        _h.Registry.McpEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task Connect_AnyExceptionOfTheDeviceIsCleanedUp()
    {
        var device = _h.AddDevice();
        device.ThrowOnConnect = new InvalidOperationException("radio exploded");

        var error = await ControlHarness.Fail(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""");

        error.Should().StartWith("connect_failed").And.Contain("radio exploded");
        device.DisconnectCalls.Should().Be(1, "the half connected link is closed again");
        _h.Registry.Get(TestIds.Of("AA")).Should().BeNull();
    }

    [Fact]
    public async Task SetOutput_AfterControlWasSwitchedOff_IsRefusedUnderTheDeviceLockAndStartsNothing()
    {
        var device = await _h.ConnectedByMcpAsync();
        _h.Settings.AllowControl = false;
        var writes = device.OutputSnapshot().Length;

        // The lease manager is what a call that already passed the tool's gate check reaches.
        var late = () => _h.Leases.Apply(device, 0, 0.3F, false, 1000);

        late.Should().Throw<OutputRefusedException>().Which.Refusal.Code.Should().Be("control_disabled");
        device.OutputSnapshot().Should().HaveCount(writes);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task SetOutput_WhileTheConnectionIsBeingReleased_IsRefused()
    {
        var device = await _h.ConnectedByMcpAsync();
        _h.Dispatcher.Blocked = true;
        var release = _h.Session.ReleaseAsync(device, "test", TimeSpan.FromSeconds(1), default);
        var writes = device.OutputSnapshot().Length;

        (await ControlHarness.Fail(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3}""")).Should().StartWith("not_owned");
        var late = () => _h.Leases.Apply(device, 0, 0.3F, false, 1000);

        late.Should().Throw<OutputRefusedException>();
        device.OutputSnapshot().Skip(writes).Where(o => o.Item2 != 0F).Should().BeEmpty();
        _h.Leases.LeaseCount.Should().Be(0);
        await _h.Pump(release, 100);
    }

    [Fact]
    public async Task SetOutput_ServerStopped_IsRefusedByTheGuard()
    {
        var device = await _h.ConnectedByMcpAsync();
        _h.Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));

        var late = () => _h.Leases.Apply(device, 0, 0.3F, false, 1000);

        late.Should().Throw<OutputRefusedException>();
    }

    [Fact]
    public async Task Probe_FailureIsTracedOncePerOutage_NotPerTick()
    {
        var device = await _h.ConnectedByMcpAsync();
        _h.Probe.Throws = true;

        await _h.Session.TickAsync();
        await _h.Session.TickAsync();
        await _h.Session.TickAsync();
        _h.Probe.Throws = false;
        await _h.Session.TickAsync();
        _h.Probe.Throws = true;
        await _h.Session.TickAsync();

        _h.Trace.Entries.ReadSince(0, 300).Entries.Count(e => e.Item.Message.Contains("page probe failed")).Should().Be(2);
        device.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public void Schemas_MatchTheDocumentedInterface()
    {
        var connect = _h.Connect.CreateInputSchema();
        connect["required"]!.AsArray().Select(r => r!.GetValue<string>()).Should().Equal("deviceId");
        connect["additionalProperties"]!.GetValue<bool>().Should().BeFalse();
        connect["properties"]!["timeoutMs"]!["maximum"]!.GetValue<long>().Should().Be(25000);
        connect["properties"]!["channels"]!["maxItems"]!.GetValue<int>().Should().Be(16);
        connect["properties"]!["channels"]!["items"]!["properties"]!["type"]!["enum"]!.AsArray().Select(e => e!.GetValue<string>()).Should().Equal("motor", "servo");

        var set = _h.Set.CreateInputSchema();
        set["properties"]!["ttlMs"]!["minimum"]!.GetValue<long>().Should().Be(100);
        set["properties"]!["ttlMs"]!["maximum"]!.GetValue<long>().Should().Be(10000);
        set["properties"]!["value"]!["minimum"]!.GetValue<double>().Should().Be(-1);
        set["properties"]!["outputs"]!["maxItems"]!.GetValue<int>().Should().Be(8);

        var raw = _h.SendRaw.CreateInputSchema();
        raw["properties"]!["ascii"]!["maxLength"]!.GetValue<int>().Should().Be(128);
        raw["properties"]!["hex"]!["maxLength"]!.GetValue<int>().Should().Be(512);
        raw["properties"]!["awaitMs"]!["maximum"]!.GetValue<long>().Should().Be(2000);

        _h.Disconnect.CreateInputSchema()["properties"]!["timeoutMs"]!["maximum"]!.GetValue<long>().Should().Be(10000);
        new IMcpTool[] { _h.Connect, _h.Disconnect, _h.Set, _h.SendRaw }.Should().OnlyContain(t => !t.IsReadOnly);
    }
}
