// Tests of calibrate_output: validation, refusals, the two actions, timeout/cancel and mutual exclusion.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// <c>calibrate_output</c> against a fake device (no hardware): the core method is never called in a refusal case.
/// </summary>
public class ControlCalibrateToolTests : IDisposable
{
    private const string ServoPlan = """[{"channel":1,"type":"servo","maxServoAngle":90,"servoBaseAngle":20},{"channel":2,"type":"motor"}]""";

    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<ControlTestDevice> ServoDevice() => await _h.ConnectedByMcpAsync("AA", ServoPlan);

    private static string Req(Device device, string rest = "") => $$"""{"deviceId":"{{device.Id}}","channel":1{{rest}}}""";

    private Task<JsonObject> Calibrate(Device device, string rest = "") => ControlHarness.Run(_h.Calibrate, Req(device, rest));

    // Audit lines written so far.
    private string[] Messages() => _h.Trace.Entries.ReadSince(0, 500, null).Entries.Select(e => e.Item.Message).ToArray();

    private Task<string> Fail(Device device, string rest = "") => ControlHarness.Fail(_h.Calibrate, Req(device, rest));

    [Fact]
    public async Task ControlOff_IsRefused_AndTheToolIsNotReadOnly()
    {
        using var h = new ControlHarness(control: false, raw: false);
        var device = h.AddDevice();

        (await ControlHarness.Fail(h.Calibrate, Req(device))).Should().StartWith("control_disabled");
        h.Calibrate.IsReadOnly.Should().BeFalse();
    }

    [Fact]
    public async Task UnknownDevice_AndBadArguments_AreRefused()
    {
        var device = await ServoDevice();

        (await ControlHarness.Fail(_h.Calibrate, """{"deviceId":"nope","channel":1}""")).Should().StartWith("unknown_device");
        (await Fail(device, ""","action":"spin" """)).Should().StartWith("ARG:");
        (await Fail(device, ""","baseAngle":10""")).Should().StartWith("ARG:").And.Contain("reset");
        (await Fail(device, ""","action":"reset","baseAngle":181""")).Should().StartWith("ARG:");
        (await ControlHarness.Fail(_h.Calibrate, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("ARG:");
        (await Fail(device, ""","timeoutMs":5""")).Should().StartWith("ARG:");
        device.CalibrateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task NotConnected_AndAppConnected_AreRefused()
    {
        var idle = _h.AddDevice("CC");
        var app = await _h.ConnectedByAppAsync("BB");

        (await Fail(idle)).Should().StartWith("not_connected");
        (await Fail(app)).Should().StartWith("not_owned");
        idle.CalibrateCalls.Should().BeEmpty();
        app.CalibrateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectingDevice_IsBusy()
    {
        var device = await ServoDevice();
        device.Force(DeviceState.Connecting);

        (await Fail(device)).Should().StartWith("device_busy");
        device.CalibrateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceUsedByTheApp_IsRefused()
    {
        var device = await ServoDevice();
        _h.Probe.InUse = [device.Id];

        (await Fail(device)).Should().StartWith("device_in_use");
        device.CalibrateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task MotorChannel_IsUnsupported()
    {
        var device = await ServoDevice();

        (await ControlHarness.Fail(_h.Calibrate, $$"""{"deviceId":"{{device.Id}}","channel":2}""")).Should().StartWith("unsupported");
        (await ControlHarness.Fail(_h.Calibrate, $$"""{"deviceId":"{{device.Id}}","channel":3}""")).Should().StartWith("unsupported");
        device.CalibrateCalls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","action":"reset" """)]
    public async Task DeviceWithoutCalibration_IsUnsupported(string rest)
    {
        var device = await ServoDevice();
        device.CalibrationSupported = false;

        (await Fail(device, rest)).Should().StartWith("unsupported");
        device.CalibrateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task ActiveLease_IsBusy_UntilItIsStopped()
    {
        var device = await ServoDevice();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":2,"value":0.5,"ttlMs":2000}""");

        (await Fail(device)).Should().StartWith("device_busy");
        device.CalibrateCalls.Should().BeEmpty();

        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":2,"value":0}""");
        (await Calibrate(device))["success"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task RawHold_AndRawOperation_AreBusy()
    {
        var device = await ServoDevice();
        _h.Leases.ArmRawHold(device, 1000, _ => { });

        (await Fail(device)).Should().StartWith("device_busy");

        _h.Leases.DropRawHold(device.Id);
        using var rawLock = await _h.Raw.TryLockAsync(device, TimeSpan.FromSeconds(1), default);
        (await Fail(device)).Should().StartWith("device_busy");
        device.CalibrateCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Auto_CallsTheCoreOnce_AndAnswersTheResultingAngle_AndAudits()
    {
        var device = await ServoDevice();
        device.CalibrateResult = (true, 0.25f);

        var json = await Calibrate(device);

        device.CalibrateCalls.Should().ContainSingle().Which.Should().Match<(string Kind, int Channel, float Value, CancellationToken Token)>(c => c.Kind == "auto" && c.Channel == 1);
        json["success"]!.GetValue<bool>().Should().BeTrue();
        json["action"]!.GetValue<string>().Should().Be("auto");
        json["baseAngle"]!.GetValue<int>().Should().Be(45);
        json["previousBaseAngle"]!.GetValue<int>().Should().Be(20);
        json["message"]!.GetValue<string>().Should().Contain("servoBaseAngle=45");
        Messages().Should().Contain(m => m.StartsWith("calibrate_output dev=") && m.Contains("action=auto"))
            .And.Contain(m => m.Contains("success=True") && m.Contains("baseAngle=45") && m.Contains("took="));
    }

    [Fact]
    public async Task Auto_WithoutSuccess_AnswersFalse_WithoutAnException()
    {
        var device = await ServoDevice();
        device.CalibrateResult = (false, 0f);

        var json = await Calibrate(device);

        json["success"]!.GetValue<bool>().Should().BeFalse();
        json["message"]!.GetValue<string>().Should().Contain("nothing changed");
    }

    [Fact]
    public async Task Reset_UsesThePlanAngle_ByDefault_AndAnExplicitAngleOverridesIt()
    {
        var device = await ServoDevice();

        var byPlan = await Calibrate(device, ""","action":"reset" """);
        var explicitAngle = await Calibrate(device, ""","action":"reset","baseAngle":-90""");

        device.CalibrateCalls.Select(c => (c.Kind, c.Value)).Should().Equal(("reset", 20 / 180f), ("reset", -90 / 180f));
        byPlan["baseAngle"]!.GetValue<int>().Should().Be(20);
        byPlan["success"]!.GetValue<bool>().Should().BeTrue();
        explicitAngle["baseAngle"]!.GetValue<int>().Should().Be(-90);
        explicitAngle["previousBaseAngle"]!.GetValue<int>().Should().Be(20);
    }

    [Fact]
    public async Task Timeout_AnswersCalibrateTimeout_AndCancelsTheTokenOfTheCore()
    {
        var device = await ServoDevice();
        device.CalibrateBehavior = token => Task.Delay(Timeout.Infinite, token);

        var task = ControlHarness.Fail(_h.Calibrate, Req(device, ""","timeoutMs":1000"""));
        await _h.Pump(task, 100);

        (await task).Should().StartWith("calibrate_timeout");
        device.CalibrateCalls.Single().Token.IsCancellationRequested.Should().BeTrue();
        _h.Guard.IsCalibrating(device.Id).Should().BeFalse();
    }

    [Fact]
    public async Task RequestCancel_AnswersCancelled_AndCancelsTheTokenOfTheCore()
    {
        var device = await ServoDevice();
        device.CalibrateBehavior = token => Task.Delay(Timeout.Infinite, token);
        using var cts = new CancellationTokenSource();

        var task = _h.Calibrate.ExecuteAsync(ControlHarness.Args(Req(device)), cts.Token);
        while (device.CalibrateCalls.Count == 0)
        {
            await Task.Yield();
        }

        cts.Cancel();

        var ex = await Assert.ThrowsAsync<McpToolException>(() => task);
        ex.Message.Should().StartWith("cancelled");
        device.CalibrateCalls.Single().Token.IsCancellationRequested.Should().BeTrue();
        _h.Guard.IsCalibrating(device.Id).Should().BeFalse();
    }

    [Fact]
    public async Task DeviceException_AnswersCalibrateFailed()
    {
        var device = await ServoDevice();
        device.CalibrateBehavior = _ => throw new InvalidOperationException("module did not answer");

        var text = await Fail(device);

        text.Should().StartWith("calibrate_failed").And.Contain("module did not answer");
        _h.Guard.IsCalibrating(device.Id).Should().BeFalse();
        Messages().Should().Contain(m => m.Contains("failed InvalidOperationException"));
    }

    [Fact]
    public async Task RunningCalibration_BlocksASecondCall_SetOutput_Raw_AndSettings()
    {
        var device = await _h.ConnectedByMcpAsync("AA", ServoPlan, withSettings: true);
        var release = new TaskCompletionSource();
        device.CalibrateBehavior = _ => release.Task;

        var first = Calibrate(device);
        while (!_h.Guard.IsCalibrating(device.Id))
        {
            await Task.Yield();
        }

        (await Fail(device)).Should().StartWith("device_busy");
        (await ControlHarness.Fail(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":2,"value":0.5}""")).Should().StartWith("device_busy");
        (await ControlHarness.Fail(_h.SendRaw, $$"""{"deviceId":"{{device.Id}}","ascii":"AT+VER"}""")).Should().StartWith("device_busy");
        (await ControlHarness.Fail(_h.SetSettings, $$$"""{"deviceId":"{{{device.Id}}}","settings":{"TestFactor":2}}""")).Should().StartWith("device_busy");
        device.CalibrateCalls.Should().ContainSingle();

        release.SetResult();
        (await first)["success"]!.GetValue<bool>().Should().BeTrue();
        _h.Guard.IsCalibrating(device.Id).Should().BeFalse();
    }
}
