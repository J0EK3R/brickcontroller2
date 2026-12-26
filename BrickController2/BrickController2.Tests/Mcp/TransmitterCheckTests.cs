// Tests of the Bluetooth warning of set_output / get_ble_traffic (TransmitterCheck): states, cache, slow and failing checks.
using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Tools;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

public sealed class TransmitterCheckTests
{
    private readonly Mock<IDeviceManager> _devices = new();
    private readonly ControlClock _clock = new();

    private TransmitterCheck Check(TimeSpan? budget = null) => new(_devices.Object, _clock, budget ?? TransmitterCheck.DefaultBudget);

    [Fact]
    public async Task BluetoothOff_GivesAWarningThatSaysOnlyWhatIsKnown()
    {
        _devices.Setup(d => d.IsBluetoothOnAsync()).ReturnsAsync(false);

        var warning = await Check().GetWarningAsync();

        warning.Should().StartWith("bluetooth_unavailable:").And.Contain("off or not available");
        warning.Should().NotContain("stick is missing", "the app cannot know that");
    }

    [Fact]
    public async Task BluetoothOn_GivesNoWarning()
    {
        _devices.Setup(d => d.IsBluetoothOnAsync()).ReturnsAsync(true);

        (await Check().GetWarningAsync()).Should().BeNull();
    }

    [Fact]
    public async Task AThrowingCheck_GivesNoWarningAndIsAskedAgainAfterTheCacheTime()
    {
        var calls = 0;
        _devices.Setup(d => d.IsBluetoothOnAsync()).Returns(() => ++calls == 1 ? throw new InvalidOperationException() : Task.FromResult(false));
        var check = Check();

        (await check.GetWarningAsync()).Should().BeNull("an unknown state stays unknown");
        _clock.Advance(TransmitterCheck.CacheTime + TimeSpan.FromMilliseconds(1));

        (await check.GetWarningAsync()).Should().NotBeNull();
    }

    [Fact]
    public async Task TheAnswerIsCachedForFiveSecondsAndRefreshedAfterwards()
    {
        var on = false;
        _devices.Setup(d => d.IsBluetoothOnAsync()).Returns(() => Task.FromResult(on));
        var check = Check();

        (await check.GetWarningAsync()).Should().NotBeNull();
        on = true;
        _clock.Advance(TimeSpan.FromSeconds(4));
        (await check.GetWarningAsync()).Should().NotBeNull("still the cached answer");
        _devices.Verify(d => d.IsBluetoothOnAsync(), Times.Once);

        _clock.Advance(TimeSpan.FromSeconds(2));
        (await check.GetWarningAsync()).Should().BeNull();
        _devices.Verify(d => d.IsBluetoothOnAsync(), Times.Exactly(2));
    }

    [Fact]
    public async Task ASlowCheck_NeverHoldsACallerLongerThanTheBudget_AndFillsTheCacheLater()
    {
        var release = new TaskCompletionSource<bool>();
        _devices.Setup(d => d.IsBluetoothOnAsync()).Returns(release.Task);
        var check = Check(TimeSpan.FromMilliseconds(30));

        var first = await check.GetWarningAsync();
        var second = await check.GetWarningAsync();

        first.Should().BeNull("nothing is known yet");
        second.Should().BeNull();
        _devices.Verify(d => d.IsBluetoothOnAsync(), Times.Once, "one check at a time, later callers share it");
        release.SetResult(false);
        for (var i = 0; i < 200 && await check.GetWarningAsync() is null; i++)
        {
            await Task.Delay(5);
        }

        (await check.GetWarningAsync()).Should().NotBeNull();
    }

    [Fact]
    public async Task SetOutput_CarriesTheWarningOnlyWhileBluetoothIsOff()
    {
        using var h = new ControlHarness();
        var device = await h.ConnectedByMcpAsync();
        var json = $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.1}""";

        var ok = await ControlHarness.Run(h.Set, json);
        h.DeviceManager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(false);
        h.Clock.Advance(TransmitterCheck.CacheTime + TimeSpan.FromSeconds(1));
        var off = await ControlHarness.Run(h.Set, json);

        ok.ContainsKey("warnings").Should().BeFalse();
        off["applied"]!.AsArray().Should().ContainSingle("the drive itself is applied as before");
        off["warnings"]!.AsArray().Should().ContainSingle().Which!.GetValue<string>().Should().StartWith("bluetooth_unavailable:");
    }

    [Fact]
    public async Task SetOutput_StillWorksWhenTheCheckThrows()
    {
        using var h = new ControlHarness();
        var device = await h.ConnectedByMcpAsync();
        h.DeviceManager.Setup(m => m.IsBluetoothOnAsync()).ThrowsAsync(new InvalidOperationException());
        h.Clock.Advance(TransmitterCheck.CacheTime + TimeSpan.FromSeconds(1));

        var result = await ControlHarness.Run(h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.1}""");

        result["applied"]!.AsArray().Should().ContainSingle();
        result.ContainsKey("warnings").Should().BeFalse();
    }

    [Fact]
    public async Task GetBleTraffic_CarriesTheWarningOnlyWhileBluetoothIsOff()
    {
        var on = true;
        _devices.SetupGet(d => d.Devices).Returns([]);
        _devices.Setup(d => d.IsBluetoothOnAsync()).Returns(() => Task.FromResult(on));
        var tool = new GetBleTrafficTool(new McpBuffers().Ble, _devices.Object, Check());

        var ok = await ControlHarness.Run(tool);
        on = false;
        _clock.Advance(TransmitterCheck.CacheTime + TimeSpan.FromSeconds(1));
        var off = await ControlHarness.Run(tool);

        ok.ContainsKey("warnings").Should().BeFalse();
        ((JsonArray)off["warnings"]!).Should().ContainSingle();
        off.ContainsKey("entries").Should().BeTrue();
    }
}
