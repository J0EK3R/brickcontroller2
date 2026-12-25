// Tests of the MCP tool advertising_shaper (read, change, refusal without allow control, not supported).
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The tool on a mocked shaper: nothing of the scheduling is tested here, only the tool contract.
/// </summary>
public class AdvertisingShaperToolTests
{
    private static AdvertisingShaperSnapshot Snapshot() => new(
        Streams: 2,
        Sets: 1,
        SetLimit: null,
        StartInFlight: false,
        Mode: "multiplexing",
        Overloaded: false,
        PinnedStreams: 0,
        new AdvertisingShaperSettings(8, 120, 500, 1000, 1000, 1000, 20, 160, AdvertisingSetType.Scannable),
        new AdvertisingShaperCounters(3, 1, "starting: Failed", null, 0, 10, 1, 2),
        new AdvertisingShaperTimings(
            new AdvertisingTimingMax(10, 12.34, null), new AdvertisingTimingMax(1, 3, null), new AdvertisingTimingMax(0, 0, null),
            new AdvertisingTimingMax(20, 5.5, null), new AdvertisingTimingMax(7, 40, null), new AdvertisingTimingMax(9, 600.3, null),
            4, 2, 1, 7.5,
            [new AdvertisingSlotCallbackInfo(
                new AdvertisingCallbackStamp(new System.DateTimeOffset(2026, 12, 24, 10, 0, 0, System.TimeSpan.Zero), "Success"), null, null,
                new System.DateTimeOffset(2026, 12, 24, 10, 0, 5, System.TimeSpan.Zero), 12, 9, 3, "Scannable", 160.0), null]),
        [new AdvertisingStreamInfo(0, 2000, "AABB", 0, false, 4, 120.34, 60.0, 0)]);

    private static (AdvertisingShaperTool Tool, Mock<IAdvertisingShaperDiagnostics> Shaper, ControlHarness Harness) Create(bool control = true)
    {
        var harness = new ControlHarness(control);
        var shaper = new Mock<IAdvertisingShaperDiagnostics>();
        shaper.Setup(s => s.GetSnapshot()).Returns(Snapshot());
        return (new AdvertisingShaperTool(harness.Gate, shaper.Object), shaper, harness);
    }

    [Fact]
    public async Task ReadWithoutArguments_ReturnsStateAndCountersAndNeverNeedsControl()
    {
        var (tool, shaper, harness) = Create(control: false);
        using (harness)
        {
            var json = await ControlHarness.Run(tool, "{}");

            json["supported"]!.GetValue<bool>().Should().BeTrue();
            json["mode"]!.GetValue<string>().Should().Be("multiplexing");
            json["setLimit"].Should().BeNull();
            json["settings"]!["minUpdateIntervalMs"]!.GetValue<int>().Should().Be(20);
            json["settings"]!["advertisingIntervalMs"]!.GetValue<int>().Should().Be(160);
            json["settings"]!["advertisingType"]!.GetValue<string>().Should().Be("scannable");
            json["counters"]!["updatesDone"]!.GetValue<long>().Should().Be(10);
            json["timings"]!["syncUpdateMs"]!["maxMs"]!.GetValue<double>().Should().Be(12.3);
            json["timings"]!["heartbeatLatenessMs"]!["maxMs"]!.GetValue<double>().Should().Be(600.3);
            json["timings"]!["gc"]!["gen0"]!.GetValue<int>().Should().Be(4);
            var set = json["timings"]!["sets"]!.AsArray().Should().ContainSingle().Which!;
            set["set"]!.GetValue<int>().Should().Be(0);
            set["lastStart"]!["status"]!.GetValue<string>().Should().Be("Success");
            set["lastUpdateCallback"].Should().BeNull();
            set["updatesIssued"]!.GetValue<long>().Should().Be(12);
            set["callbacksReceived"]!.GetValue<long>().Should().Be(9);
            set["callbacksMissing"]!.GetValue<long>().Should().Be(3);
            set["lastUpdateIssuedAt"].Should().NotBeNull();
            set["startedType"]!.GetValue<string>().Should().Be("scannable");
            set["startedIntervalMs"]!.GetValue<double>().Should().Be(160);
            json["streamList"]!.AsArray().Should().ContainSingle().Which!["lastBytes"]!.GetValue<string>().Should().Be("AABB");
            shaper.Verify(s => s.Apply(It.IsAny<AdvertisingShaperChange>()), Times.Never);
        }
    }

    [Fact]
    public async Task Change_IsAppliedWithTheValidatedValues()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            await ControlHarness.Run(tool, """{"maxSets":2,"dwellMs":150,"resetCounters":true}""");

            var expected = new AdvertisingShaperChange(MaxSets: 2, DwellMs: 150, ResetCounters: true);
            shaper.Verify(s => s.Apply(expected), Times.Once);
        }
    }

    [Fact]
    public async Task MinUpdateInterval_IsAppliedAndHasTheProductionDefaultInTheSchema()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            var property = tool.CreateInputSchema()["properties"]!["minUpdateIntervalMs"]!;
            property["minimum"]!.GetValue<long>().Should().Be(20);
            property["maximum"]!.GetValue<long>().Should().Be(1000);
            property["default"]!.GetValue<long>().Should().Be(20);

            await ControlHarness.Run(tool, """{"minUpdateIntervalMs":100}""");

            // built outside the lambda: expression trees do not allow named arguments out of position
            var expected = new AdvertisingShaperChange(null, null, null, false, 100);
            shaper.Verify(s => s.Apply(expected), Times.Once);
        }
    }

    [Fact]
    public async Task MaxSets_AcceptsUpTo32AndDefaultsTo32InTheSchema()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            var maxSets = tool.CreateInputSchema()["properties"]!["maxSets"]!;
            maxSets["minimum"]!.GetValue<long>().Should().Be(1);
            maxSets["maximum"]!.GetValue<long>().Should().Be(32);
            maxSets["default"]!.GetValue<long>().Should().Be(32);

            await ControlHarness.Run(tool, """{"maxSets":32}""");

            shaper.Verify(s => s.Apply(new AdvertisingShaperChange(MaxSets: 32)), Times.Once);
        }
    }

    [Fact]
    public async Task Change_WithoutAllowControl_IsRefusedAndNothingIsApplied()
    {
        var (tool, shaper, harness) = Create(control: false);
        using (harness)
        {
            (await ControlHarness.Fail(tool, """{"maxSets":2}""")).Should().StartWith("control_disabled");

            shaper.Verify(s => s.Apply(It.IsAny<AdvertisingShaperChange>()), Times.Never);
        }
    }

    [Theory]
    [InlineData("""{"maxSets":0}""")]
    [InlineData("""{"maxSets":33}""")]
    [InlineData("""{"dwellMs":5}""")]
    [InlineData("""{"minUpdateIntervalMs":19}""")]
    [InlineData("""{"minUpdateIntervalMs":1001}""")]
    [InlineData("""{"maxSets":"yes"}""")]
    [InlineData("""{"advertisingIntervalMs":19}""")]
    [InlineData("""{"advertisingIntervalMs":1001}""")]
    [InlineData("""{"advertisingType":"broadcast"}""")]
    [InlineData("""{"restartSet":-1}""")]
    [InlineData("""{"restartSet":1}""")] // the snapshot has one running set
    [InlineData("""{"restartSet":0,"restartAllSets":true}""")]
    [InlineData("""{"restartAllSets":"yes"}""")]
    [InlineData("""{"maxSets":2,"restartSet":5}""")]
    [InlineData("""{"unknown":1}""")]
    public async Task InvalidArguments_AreRejectedBeforeAnythingIsApplied(string json)
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            await ControlHarness.Fail(tool, json);

            shaper.Verify(s => s.Apply(It.IsAny<AdvertisingShaperChange>()), Times.Never);
            shaper.Verify(s => s.RestartSetsAsync(It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task PlatformWithoutShaper_AnswersNotSupported()
    {
        using var harness = new ControlHarness();
        var tool = new AdvertisingShaperTool(harness.Gate);

        var json = await ControlHarness.Run(tool, """{"maxSets":2}""");

        json["supported"]!.GetValue<bool>().Should().BeFalse();
        json["message"]!.GetValue<string>().Should().Contain("Not supported");
    }

    [Fact]
    public async Task RestartSet_IsRestartedAfterTheChangeAndAnswersPerSet()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            var order = new List<string>();
            shaper.Setup(s => s.Apply(It.IsAny<AdvertisingShaperChange>())).Callback(() => order.Add("apply"));
            shaper.Setup(s => s.RestartSetsAsync(It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
                .Callback(() => order.Add("restart"))
                .ReturnsAsync(new AdvertisingRestartResult([new AdvertisingRestartedSet(0, true, true, null)]));

            var json = await ControlHarness.Run(tool, """{"restartSet":0,"advertisingType":"nonconnectable","advertisingIntervalMs":100}""");

            order.Should().Equal("apply", "restart");
            var expected = new AdvertisingShaperChange(AdvertisingIntervalMs: 100, AdvertisingType: AdvertisingSetType.NonConnectable);
            shaper.Verify(s => s.Apply(expected), Times.Once);
            shaper.Verify(s => s.RestartSetsAsync(It.Is<IReadOnlyList<int>?>(l => l!.Count == 1 && l[0] == 0), It.IsAny<CancellationToken>()), Times.Once);
            var set = json["restart"]!["restarted"]!.AsArray().Should().ContainSingle().Which!;
            set["set"]!.GetValue<int>().Should().Be(0);
            set["started"]!.GetValue<bool>().Should().BeTrue();
            json["restart"]!["allStarted"]!.GetValue<bool>().Should().BeTrue();
        }
    }

    [Fact]
    public async Task ChangedAdvertisingType_RestartsAllSetsAfterTheChange()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            var order = new List<string>();
            shaper.Setup(s => s.Apply(It.IsAny<AdvertisingShaperChange>())).Callback(() => order.Add("apply"));
            shaper.Setup(s => s.RestartSetsAsync(It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
                .Callback(() => order.Add("restart"))
                .ReturnsAsync(new AdvertisingRestartResult([new AdvertisingRestartedSet(0, true, true, null)]));

            // the snapshot reports "scannable", so "connectable" is a change
            var json = await ControlHarness.Run(tool, """{"advertisingType":"connectable"}""");

            order.Should().Equal("apply", "restart");
            shaper.Verify(s => s.RestartSetsAsync(It.Is<IReadOnlyList<int>?>(l => l!.Count == 1 && l[0] == 0), It.IsAny<CancellationToken>()), Times.Once);
            json["restart"]!["allStarted"]!.GetValue<bool>().Should().BeTrue();
        }
    }

    [Fact]
    public async Task UnchangedAdvertisingType_DoesNotRestart()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            await ControlHarness.Run(tool, """{"advertisingType":"scannable"}""");

            shaper.Verify(s => s.RestartSetsAsync(It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task RestartAllSets_RequestsEveryRunningSet()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            shaper.Setup(s => s.RestartSetsAsync(It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AdvertisingRestartResult([new AdvertisingRestartedSet(0, false, false, "no start callback in time")]));

            var json = await ControlHarness.Run(tool, """{"restartAllSets":true}""");

            shaper.Verify(s => s.RestartSetsAsync(It.Is<IReadOnlyList<int>?>(l => l!.Count == 1 && l[0] == 0), It.IsAny<CancellationToken>()), Times.Once);
            json["restart"]!["allStarted"]!.GetValue<bool>().Should().BeFalse();
            json["restart"]!["restarted"]![0]!["note"]!.GetValue<string>().Should().Be("no start callback in time");
        }
    }

    [Fact]
    public async Task Restart_WithoutAllowControl_IsRefused()
    {
        var (tool, shaper, harness) = Create(control: false);
        using (harness)
        {
            (await ControlHarness.Fail(tool, """{"restartAllSets":true}""")).Should().StartWith("control_disabled");

            shaper.Verify(s => s.RestartSetsAsync(It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task AdvertisingSettings_AreAppliedAndHaveSchemaDefaults()
    {
        var (tool, shaper, harness) = Create();
        using (harness)
        {
            var schema = tool.CreateInputSchema()["properties"]!;
            schema["advertisingIntervalMs"]!["default"]!.GetValue<long>().Should().Be(0);
            schema["advertisingType"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("connectable", "scannable", "nonconnectable");
            tool.Description.Should().Contain("NEXT START");

            await ControlHarness.Run(tool, """{"advertisingIntervalMs":0,"advertisingType":"Scannable"}""");

            var expected = new AdvertisingShaperChange(AdvertisingIntervalMs: 0, AdvertisingType: AdvertisingSetType.Scannable);
            shaper.Verify(s => s.Apply(expected), Times.Once);
        }
    }
}
