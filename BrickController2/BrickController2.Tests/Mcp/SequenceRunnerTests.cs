// Tests of the sequence sampler and of start_sequence / stop_sequence: every way a run can end must leave the motor at zero.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Sequences;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public sealed class SequenceSamplerTests
{
    private static readonly (float, int)[] Steps = [(0.2f, 100), (0.8f, 100), (-0.4f, 200)];

    private static float? At((float, int)[] points, bool loop, bool interpolate, int ms)
        => SequenceSampler.TryValueAt(points, loop, interpolate, ms, out var value) ? value : null;

    [Theory]
    [InlineData(0, 0.2f)]
    [InlineData(99, 0.2f)]
    [InlineData(100, 0.8f)]
    [InlineData(199, 0.8f)]
    [InlineData(200, -0.4f)]
    [InlineData(399, -0.4f)]
    public void Steps_HoldTheValueOfTheirPoint(int ms, float expected) => At(Steps, false, false, ms).Should().Be(expected);

    [Fact]
    public void NonLooping_EndsAtTheTotalDuration_AndLoopingWrapsAround()
    {
        At(Steps, false, false, 400).Should().BeNull();
        At(Steps, false, false, 5000).Should().BeNull();
        At(Steps, true, false, 400).Should().Be(0.2f);
        At(Steps, true, false, 550).Should().Be(0.8f);
    }

    [Theory]
    [InlineData(0, 0.2f)]
    [InlineData(50, 0.5f)]
    [InlineData(150, 0.2f)]
    [InlineData(300, -0.4f)]
    public void Interpolation_GlidesToTheNextPoint_AndTheLastSegmentOfASequenceStaysFlat(int ms, float expected)
        => At(Steps, false, true, ms).Should().BeApproximately(expected, 1e-5f);

    [Fact]
    public void Interpolation_OfALoopGlidesFromTheLastPointBackToTheFirst()
        => At(Steps, true, true, 300).Should().BeApproximately(-0.1f, 1e-5f);

    [Fact]
    public void EmptyOrZeroDuration_IsOver()
    {
        At([], true, true, 0).Should().BeNull();
        At([(0.5f, 0)], true, false, 0).Should().BeNull();
    }
}

public sealed class SequenceRunnerTests : IDisposable
{
    private readonly CreationRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static Task<JsonObject> Run(IMcpTool tool, string json = "{}") => ControlHarness.Run(tool, json);

    private static Task<string> Fail(IMcpTool tool, string json = "{}") => ControlHarness.Fail(tool, json);

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    private static string Start(string sequence, string deviceId = "SBrick#AA", int channel = 0, string extra = "")
        => $$"""{"sequence":"{{sequence}}","deviceId":"{{deviceId}}","channel":{{channel}}{{(extra.Length > 0 ? "," + extra : string.Empty)}}}""";

    // A connected, MCP-owned device and a sequence "Wave" (0.5 for 200 ms, then 1 for 200 ms).
    private async Task<ControlTestDevice> ReadyAsync(string address = "AA", string? channels = null)
    {
        if (!_rig.Manager.Sequences.Any(s => s.Name == "Wave"))
        {
            await _rig.AddSequenceAsync("Wave", false, false, (0.5f, 200), (1f, 200));
        }

        return await _rig.H.ConnectedByMcpAsync(address, channels);
    }

    private void Step(int ms, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            _rig.H.Clock.Advance(Ms(ms));
        }
    }

    private static (int, float)[] Writes(ControlTestDevice device) => device.OutputSnapshot().Select(o => (o.Channel, o.Value)).ToArray();

    // ---- preconditions ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Start_IsRefusedWithControlOff_NotConnected_NotOwned_AndForBadInput()
    {
        var device = await ReadyAsync();
        var plain = _rig.H.AddDevice("CC");
        var app = await _rig.H.ConnectedByAppAsync("BB");
        var written = device.OutputSnapshot().Length;

        (await Fail(_rig.StartSeq, Start("Wave", plain.Id))).Should().StartWith("not_connected:");
        (await Fail(_rig.StartSeq, Start("Wave", app.Id))).Should().StartWith("not_owned:");
        (await Fail(_rig.StartSeq, Start("Wave", "SBrick#NOPE"))).Should().StartWith("unknown_device:");
        (await Fail(_rig.StartSeq, Start("Nope"))).Should().StartWith("unknown_sequence:");
        (await Fail(_rig.StartSeq, Start("Wave", channel: 9))).Should().StartWith("ARG:");
        (await Fail(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":50"))).Should().StartWith("ARG:");
        (await Fail(_rig.StartSeq, Start("Wave", extra: "\"loops\":1"))).Should().StartWith("ARG:");
        (await Fail(_rig.StartSeq, """{"sequence":"Wave","deviceId":"SBrick#AA"}""")).Should().StartWith("ARG:");
        await _rig.Manager.AddSequenceAsync("Empty");
        (await Fail(_rig.StartSeq, Start("Empty"))).Should().StartWith("ARG:");
        _rig.H.Guard.TryBegin(device.Id);
        (await Fail(_rig.StartSeq, Start("Wave"))).Should().StartWith("device_busy:");

        device.OutputSnapshot().Length.Should().Be(written, "no refused call wrote anything");
        _rig.H.Settings.AllowControl = false;
        (await Fail(_rig.StartSeq, Start("Wave"))).Should().StartWith("control_disabled:");
        (await Fail(_rig.StopSeq)).Should().StartWith("control_disabled:");
        device.OutputSnapshot().Skip(written).Should().OnlyContain(o => o.Value == 0f, "switching control off only wrote zeros");
        _rig.Runner.ActiveRuns().Should().BeEmpty();
    }

    [Fact]
    public async Task Start_RefusesABusyChannelAndTheNinthRun()
    {
        var a = await ReadyAsync("AA");
        var b = await ReadyAsync("BB");
        var c = await ReadyAsync("CC");
        await Run(_rig.H.Set, $$"""{"deviceId":"{{a.Id}}","channel":1,"value":0.3,"ttlMs":5000}""");

        (await Fail(_rig.StartSeq, Start("Wave", a.Id, 1))).Should().StartWith("channel_busy:");
        await Run(_rig.StartSeq, Start("Wave", a.Id, 0, "\"maxMs\":5000"));
        (await Fail(_rig.StartSeq, Start("Wave", a.Id, 0))).Should().StartWith("channel_busy:");
        for (var i = 1; i < 4; i++)
        {
            await Run(_rig.StartSeq, Start("Wave", b.Id, i, "\"maxMs\":5000"));
        }

        await Run(_rig.StartSeq, Start("Wave", b.Id, 0, "\"maxMs\":5000"));
        for (var i = 0; i < 3; i++)
        {
            await Run(_rig.StartSeq, Start("Wave", c.Id, i, "\"maxMs\":5000"));
        }

        _rig.Runner.ActiveRuns().Should().HaveCount(8);
        (await Fail(_rig.StartSeq, Start("Wave", c.Id, 3))).Should().StartWith("too_many_runs:");
        c.OutputSnapshot().Should().HaveCount(3, "the refused 9th run wrote nothing");
    }

    // ---- normal course ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Run_WritesTheValueAtEachTick_RenewsA250msLease_AndEndsAtZeroAfterTheLastPoint()
    {
        var device = await ReadyAsync();
        var baselineTimers = _rig.H.Clock.ActiveTimers;

        var answer = await Run(_rig.StartSeq, Start("Wave"));

        answer["run"]!["kind"]!.GetValue<string>().Should().Be("motor");
        answer["run"]!["maxMs"]!.GetValue<int>().Should().Be(400, "the default is the total duration");
        answer["runs"]!.AsArray().Should().ContainSingle();
        Writes(device).Should().Equal((0, 0.5f));
        var lease = _rig.H.Leases.GetLeases(device.Id).Single();
        (lease.Deadline - _rig.H.Clock.GetUtcNow()).Should().Be(Ms(250));

        Step(50, 3);
        Writes(device).Distinct().Should().Equal((0, 0.5f));
        Step(50, 1);
        Writes(device).Last().Should().Be((0, 1f), "after 200 ms the second point is active");
        _rig.H.Leases.GetLeases(device.Id).Single().Value.Should().Be(1f);
        Step(50, 4);

        Writes(device).Last().Should().Be((0, 0f));
        _rig.H.Leases.GetLeases(device.Id).Should().BeEmpty();
        _rig.Runner.ActiveRuns().Should().BeEmpty();
        _rig.Runner.FinishedRuns().Single().EndReason.Should().Be("completed");
        _rig.Runner.HasTimer.Should().BeFalse();
        var count = device.OutputSnapshot().Length;
        Step(50, 10);
        device.OutputSnapshot().Length.Should().Be(count, "nothing is written after the end");
        _rig.H.Clock.ActiveTimers.Should().Be(baselineTimers, "the runner and the lease timer are gone with the last run");
    }

    [Fact]
    public async Task Run_ClampsStoredValuesToMinusOneToOne_AndTreatsNaNAsZero()
    {
        var device = await ReadyAsync();
        await _rig.AddSequenceAsync("Wild", false, false, (2.5f, 100), (-3f, 100), (float.NaN, 100), (float.PositiveInfinity, 100));

        await Run(_rig.StartSeq, Start("Wild"));
        Step(50, 8);

        Writes(device).Select(w => w.Item2).Distinct().Should().BeEquivalentTo([1f, -1f, 0f]);
        device.OutputSnapshot().Should().OnlyContain(o => !float.IsNaN(o.Value) && o.Value >= -1f && o.Value <= 1f);
        var inverted = await Run(_rig.StartSeq, Start("Wild", extra: "\"invert\":true"));
        inverted["run"]!["kind"]!.GetValue<string>().Should().Be("motor");
        Step(50, 8);
        device.OutputSnapshot().Should().OnlyContain(o => !float.IsNaN(o.Value) && o.Value >= -1f && o.Value <= 1f);
    }

    [Fact]
    public async Task Run_IsBoundedByMaxMs_AlsoForALoop_AndLoopsDefaultToTenSeconds()
    {
        var device = await ReadyAsync();
        await _rig.AddSequenceAsync("Loop", true, false, (0.5f, 100), (-0.5f, 100));

        var loop = await Run(_rig.StartSeq, Start("Loop"));
        loop["run"]!["maxMs"]!.GetValue<int>().Should().Be(10000);
        await Run(_rig.StopSeq);
        var bounded = await Run(_rig.StartSeq, Start("Loop", extra: "\"maxMs\":300"));
        bounded["run"]!["maxMs"]!.GetValue<int>().Should().Be(300);
        Step(50, 7);

        _rig.Runner.ActiveRuns().Should().BeEmpty();
        _rig.Runner.FinishedRuns()[0].EndReason.Should().Be("max_duration");
        Writes(device).Last().Should().Be((0, 0f));
        Writes(device).Select(w => w.Item2).Should().Contain(-0.5f).And.Contain(0.5f);
    }

    [Fact]
    public async Task Run_InvertNegatesTheValues_AndAServoChannelEndsInTheCentre()
    {
        var device = await ReadyAsync(channels: """[{"channel":2,"type":"servo"}]""");

        var answer = await Run(_rig.StartSeq, Start("Wave", channel: 2, extra: "\"invert\":true"));

        answer["run"]!["kind"]!.GetValue<string>().Should().Be("servo");
        Writes(device).Should().Equal((2, -0.5f));
        _rig.H.Leases.GetLeases(device.Id).Single().Servo.Should().BeTrue();
        Step(50, 9);
        Writes(device).Should().Contain((2, -1f)).And.Subject.Last().Should().Be((2, 0f), "value 0 is the servo centre");
    }

    [Fact]
    public async Task Run_KeepsTheChannelThroughAZeroPoint()
    {
        var device = await ReadyAsync();
        await _rig.AddSequenceAsync("Pause", false, false, (0.5f, 100), (0f, 200), (0.7f, 100));

        await Run(_rig.StartSeq, Start("Pause"));
        Step(50, 3);

        _rig.H.Leases.GetLeases(device.Id).Should().ContainSingle("a zero point does not drop the lease, other writers stay locked out");
        (await Fail(_rig.StartSeq, Start("Pause"))).Should().StartWith("channel_busy:");
        Step(50, 6);
        Writes(device).Last().Should().Be((0, 0f));
    }

    // ---- stopping ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task StopSequence_ByRunDeviceAndAll_WritesZeroAndNothingAfterwards()
    {
        var a = await ReadyAsync("AA");
        var b = await ReadyAsync("BB");
        var first = await Run(_rig.StartSeq, Start("Wave", a.Id, 0, "\"maxMs\":5000"));
        await Run(_rig.StartSeq, Start("Wave", a.Id, 1, "\"maxMs\":5000"));
        await Run(_rig.StartSeq, Start("Wave", b.Id, 0, "\"maxMs\":5000"));
        Step(50, 2);

        var byRun = await Run(_rig.StopSeq, $$"""{"runId":{{first["run"]!["id"]}}}""");
        byRun["stopped"]![0]!["reason"]!.GetValue<string>().Should().Be("stopped");
        byRun["runs"]!.AsArray().Should().HaveCount(2);
        var byChannel = await Run(_rig.StopSeq, $$"""{"deviceId":"{{a.Id}}","channel":1}""");
        byChannel["stopped"]!.AsArray().Should().ContainSingle();
        var all = await Run(_rig.StopSeq);
        all["stopped"]!.AsArray().Should().ContainSingle();
        all["runs"]!.AsArray().Should().BeEmpty();
        (await Run(_rig.StopSeq))["stopped"]!.AsArray().Should().BeEmpty("nothing running is not an error");

        a.OutputSnapshot().Where(o => o.Channel == 0).Last().Value.Should().Be(0f);
        a.OutputSnapshot().Where(o => o.Channel == 1).Last().Value.Should().Be(0f);
        b.OutputSnapshot().Last().Value.Should().Be(0f);
        var counts = (a.OutputSnapshot().Length, b.OutputSnapshot().Length);
        Step(50, 10);
        (a.OutputSnapshot().Length, b.OutputSnapshot().Length).Should().Be(counts, "no late write of the runner after a stop");
        _rig.H.Leases.LeaseCount.Should().Be(0);
        (await Fail(_rig.StopSeq, """{"runId":99}""")).Should().StartWith("unknown_run:");
        (await Fail(_rig.StopSeq, """{"runId":1,"deviceId":"x"}""")).Should().StartWith("ARG:");
        (await Fail(_rig.StopSeq, """{"channel":1}""")).Should().StartWith("ARG:");
    }

    [Fact]
    public async Task StopAll_EndsTheRunWithoutALateWrite()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        Step(50, 2);

        _rig.H.Session.EmergencyStop("test");
        var after = device.OutputSnapshot();
        after.Last().Value.Should().Be(0f);
        Step(50, 6);

        device.OutputSnapshot().Should().Equal(after);
        _rig.Runner.ActiveRuns().Should().BeEmpty();
        _rig.Runner.FinishedRuns().Single().EndReason.Should().Be("stopped");
    }

    [Fact]
    public async Task DisconnectDevice_EndsTheRunWithoutALateWrite()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        Step(50, 2);

        await Run(_rig.H.Disconnect, $$"""{"deviceId":"{{device.Id}}"}""");
        var after = device.OutputSnapshot();
        Step(50, 6);

        after.Last().Value.Should().Be(0f);
        device.OutputSnapshot().Should().Equal(after);
        _rig.Runner.ActiveRuns().Should().BeEmpty();
        _rig.Runner.FinishedRuns().Single().EndReason.Should().BeOneOf("disconnected", "link_lost");
    }

    [Fact]
    public async Task ControlSwitchedOff_EndsTheRunWithoutALateWrite()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        Step(50, 2);

        _rig.H.Settings.AllowControl = false;
        var after = device.OutputSnapshot();
        Step(50, 6);

        after.Last().Value.Should().Be(0f);
        device.OutputSnapshot().Should().Equal(after);
        _rig.Runner.FinishedRuns().Single().EndReason.Should().Be("control_off");
    }

    [Fact]
    public async Task LostLink_EndsTheRunAndWritesNothingToTheDeadDevice()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        Step(50, 2);
        var before = device.OutputSnapshot();

        device.Force(DeviceState.Disconnected);
        Step(50, 4);

        device.OutputSnapshot().Should().Equal(before);
        _rig.Runner.FinishedRuns().Single().EndReason.Should().Be("link_lost");
        _rig.Runner.HasTimer.Should().BeFalse();
    }

    [Fact]
    public async Task APageTakingTheDeviceOver_EndsTheRunWithoutALateWrite()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        Step(50, 2);

        _rig.H.Probe.InUse = [device.Id];
        await _rig.H.Session.TickAsync();
        var after = device.OutputSnapshot();
        Step(50, 6);

        after.Last().Value.Should().Be(0f);
        device.OutputSnapshot().Should().Equal(after);
        _rig.Runner.ActiveRuns().Should().BeEmpty();
    }

    [Fact]
    public async Task SetOutputOnTheChannel_EndsTheRunWithoutClobberingTheNewLease()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        Step(50, 2);

        await Run(_rig.H.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":-0.3,"ttlMs":2000}""");
        Step(50, 4);

        _rig.Runner.FinishedRuns().Single().EndReason.Should().Be("interrupted");
        device.OutputSnapshot().Last().Should().Be((0, -0.3f), "the run wrote nothing after the user's value");
        _rig.H.Leases.GetLeases(device.Id).Single().Value.Should().Be(-0.3f);

        await Run(_rig.StartSeq, Start("Wave", channel: 1, extra: "\"maxMs\":5000"));
        await Run(_rig.H.Set, $$"""{"deviceId":"{{device.Id}}","channel":1,"value":0}""");
        Step(50, 3);
        _rig.Runner.FinishedRuns()[0].EndReason.Should().Be("stopped", "set_output 0 stops the run, too");
        device.OutputSnapshot().Last().Should().Be((1, 0f));
    }

    // ---- failures ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ADeviceThatThrowsOnATick_EndsTheRunAsErrorAndStillWritesTheZero()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        var calls = 0;
        device.OnSetOutput = () =>
        {
            if (++calls == 1)
            {
                throw new InvalidOperationException("write failed once");
            }
        };

        Step(50, 1);

        _rig.Runner.FinishedRuns().Single().EndReason.Should().Be("error");
        device.OutputSnapshot().Last().Should().Be((0, 0f), "the zero was written by the second attempt");
        _rig.H.Leases.GetLeases(device.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceThatCannotEvenTakeTheZero_LeavesTheLeaseToExpireAndTheExpiryStopsIt()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        device.FailAllWrites = true;

        Step(50, 1);

        _rig.Runner.FinishedRuns().Single().EndReason.Should().Be("error");
        _rig.H.Leases.GetLeases(device.Id).Should().ContainSingle("the lease stays on purpose so that its expiry takes over");
        device.FailAllWrites = false;
        Step(50, 8);

        device.OutputSnapshot().Last().Should().Be((0, 0f), "the lease expiry wrote the zero");
        _rig.H.Leases.GetLeases(device.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task AFailingFirstWrite_StartsNothing()
    {
        var device = await ReadyAsync();
        device.FailAllWrites = true;

        (await Fail(_rig.StartSeq, Start("Wave"))).Should().StartWith("set_failed:");

        _rig.Runner.ActiveRuns().Should().BeEmpty();
        _rig.H.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task IfTheRunnerDies_TheLeaseExpiresWithin250msAndWritesZero()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));
        _rig.Runner.Dispose();

        Step(50, 8);

        device.OutputSnapshot().Last().Should().Be((0, 0f));
        _rig.H.Leases.LeaseCount.Should().Be(0);
    }

    // ---- visibility and protection of the sequence --------------------------------------------------------------------------------

    [Fact]
    public async Task RunningSequences_AreVisibleAndProtectedFromChanges()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));

        var list = await Run(_rig.Sequences);
        list["sequences"]!.AsArray().Single(s => s!["name"]!.GetValue<string>() == "Wave")!["running"]!.GetValue<bool>().Should().BeTrue();
        list["runs"]!.AsArray().Should().ContainSingle().Which!["deviceId"]!.GetValue<string>().Should().Be(device.Id);
        (await Fail(_rig.UpdateSeq, """{"sequence":"Wave","loop":true}""")).Should().StartWith("sequence_running:");
        (await Fail(_rig.DeleteSeq, """{"sequence":"Wave"}""")).Should().StartWith("sequence_running:");
        var replace = (await Run(_rig.ExportSeq))["bundle"]!.AsObject();
        replace["sequences"]![0]!["loop"] = true;
        (await Fail(_rig.ImportSeq, $$"""{"bundle":{{replace.ToJsonString()}},"onConflict":"replace"}""")).Should().StartWith("sequence_running:");
        _rig.H.Leases.GetLeases(device.Id).Should().ContainSingle("the run is an ordinary lease, so get_outputs shows it");

        await Run(_rig.StopSeq);
        var after = await Run(_rig.Sequences);
        after["runs"]!.AsArray().Should().BeEmpty();
        after["lastRuns"]!.AsArray().Should().ContainSingle().Which!["endReason"]!.GetValue<string>().Should().Be("stopped");
        await Run(_rig.UpdateSeq, """{"sequence":"Wave","loop":true}""");
    }

    [Fact]
    public async Task TheRunUsesASnapshot_AndTheVersionIsOnePointEight()
    {
        var device = await ReadyAsync();
        await Run(_rig.StartSeq, Start("Wave", extra: "\"maxMs\":5000"));

        _rig.Manager.Sequences.Single().ControlPoints[0].Value = -1f;
        Step(50, 2);

        Writes(device).Select(w => w.Item2).Should().OnlyContain(v => v == 0.5f, "later edits cannot reach a running run");
        McpServerVersion.Current.Should().Be("1.11.0");
        _rig.StartSeq.IsReadOnly.Should().BeFalse();
    }
}
