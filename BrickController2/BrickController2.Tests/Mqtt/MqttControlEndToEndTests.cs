// End to end: MQTT messages -> input device -> real PlayLogic with real sequence and macro players -> recording device.
// These tests document what a release does NOT stop (latched actions) and prove that the stop does.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

// the control tests make devices apply outputs, which the static output observers see (for example the live value publisher of
// other tests): they run in the observer collection, one class after the other
[Collection("DeviceOutputObservers")]
public sealed class MqttControlEndToEndTests : IDisposable
{
    private readonly RecordingDevice _motor = new("00:00:00:00:00:01");
    private readonly ControlRig _rig;
    private readonly Mock<ICreationManager> _creations = new();
    private readonly MacroPlayer _macros = new(NullLogger<MacroPlayer>.Instance);
    private readonly SequencePlayer _sequences;
    private readonly PlayLogic _play;

    public MqttControlEndToEndTests()
    {
        _rig = new ControlRig(true, _motor);
        _creations.SetupGet(c => c.Sequences).Returns([]);
        _sequences = new SequencePlayer(_rig.DeviceManager);
        _play = new PlayLogic(_creations.Object, _rig.DeviceManager, _sequences, _macros);
        _rig.Stop.StopPlaybacks = _play.StopAllOutputs; // this playback only, not the static registry of other tests
        _rig.Manager.InputDeviceEvent += (_, e) => _play.ProcessGameControllerEvent(e);
        _rig.Feature.Start();
        _rig.Listen();
        _sequences.StartPlayer(); // the sequence timer of the Play page
    }

    public void Dispose()
    {
        _sequences.StopPlayer();
        _rig.Dispose();
    }

    // ---- profile helpers -------------------------------------------------------------------------------------------------

    private void MapButton(string code, ControllerButtonType type, string sequence = "", string macro = "")
        => Map(InputDeviceEventType.Button, code, new ControllerAction
        {
            DeviceId = _motor.Id, Channel = 0, ButtonType = type, MaxOutputPercent = 100, AxisActiveZonePercent = 100, SequenceName = sequence, MacroId = macro,
        });

    private void MapAxis(string code, ControllerAxisType type)
        => Map(InputDeviceEventType.Axis, code, new ControllerAction
        {
            DeviceId = _motor.Id, Channel = 0, AxisType = type, MaxOutputPercent = 100, AxisActiveZonePercent = 100,
        });

    private void Map(InputDeviceEventType eventType, string code, ControllerAction action)
    {
        _play.ActiveProfile ??= new ControllerProfile();
        var controllerEvent = new ControllerEvent { ControllerId = "MQTT 1", EventType = eventType, EventCode = code };
        controllerEvent.ControllerActions.Add(action);
        _play.ActiveProfile.ControllerEvents.Add(controllerEvent);
    }

    private void Tap(string code)
    {
        _rig.Receive($"input/1/button/{code}", "1");
        _rig.Receive($"input/1/button/{code}", "0");
    }

    // ---- what a release does and does not stop ---------------------------------------------------------------------------

    [Fact]
    public void MappedAxis_DrivesTheMotor_AndStopsOnRelease()
    {
        MapAxis("x", ControllerAxisType.Normal);

        _rig.Receive("input/1/axis/x", "0.8");
        _motor.Last(0).Should().Be(0.8f);

        _rig.Receive("input/1/axis/x", "0");
        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public void MappedAxis_StopsWhenTheWatchdogExpires()
    {
        MapAxis("x", ControllerAxisType.Normal);
        _rig.Receive("input/1/axis/x", "0.8");

        _rig.Advance(TimeSpan.FromMilliseconds(2250));

        _motor.Last(0).Should().Be(0f);
        _motor.Writes.Should().Contain((0, 0.8f));
    }

    [Fact]
    public void HeldNormalButton_FollowsTheMessages()
    {
        MapButton("a", ControllerButtonType.Normal);

        _rig.Receive("input/1/button/a", "1");
        _motor.Last(0).Should().Be(1f);
        _rig.Receive("input/1/button/a", "0");
        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public void ToggleButton_StaysOnAfterTheRelease_AndStopAllTurnsItOffAndResetsIt()
    {
        MapButton("t", ControllerButtonType.SimpleToggle);

        Tap("t");
        _motor.Last(0).Should().Be(1f, "the release of a toggle button does nothing: the motor keeps running");

        _rig.Receive("cmd/stop_all", "1");
        _motor.Last(0).Should().Be(0f);

        Tap("t");
        _motor.Last(0).Should().Be(1f, "after the stop the next press switches the motor on, it does not 'toggle off'");
    }

    [Fact]
    public void ToggleButton_IsStoppedByTheHeartbeat_WhenThePublisherDies()
    {
        MapButton("t", ControllerButtonType.SimpleToggle);
        _rig.Receive("input/1/alive", "1");
        Tap("t");
        _motor.Last(0).Should().Be(1f);

        _rig.Advance(TimeSpan.FromMilliseconds(2250));

        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public void ToggleButton_WithoutAHeartbeat_IsNotStoppedByTheWatchdog()
    {
        // documented limit: latched actions have no lease unless the publisher sends the heartbeat
        MapButton("t", ControllerButtonType.SimpleToggle);
        Tap("t");

        _rig.Advance(TimeSpan.FromSeconds(30));

        _motor.Last(0).Should().Be(1f);
    }

    [Fact]
    public void AcceleratorButton_RestartsFromZeroAfterAStop()
    {
        MapButton("up", ControllerButtonType.Accelerator);

        Tap("up");
        Tap("up");
        Tap("up");
        _motor.Last(0).Should().BeApproximately(0.3f, 0.0001f);

        _rig.Receive("cmd/stop_all", "1");
        _motor.Last(0).Should().Be(0f);

        Tap("up");
        _motor.Last(0).Should().BeApproximately(0.1f, 0.0001f);
    }

    [Fact]
    public void TrainAxis_KeepsRunningAfterTheRelease_ButNotAfterTheStop()
    {
        MapAxis("x", ControllerAxisType.Train);

        _rig.Receive("input/1/axis/x", "1");
        _rig.Receive("input/1/axis/x", "0");
        _motor.Last(0).Should().Be(1f, "a train axis ignores the return to zero by design");

        _rig.Receive("cmd/stop_all", "1");
        _motor.Last(0).Should().Be(0f);

        _rig.Receive("input/1/axis/x", "0.5");
        _motor.Last(0).Should().Be(0.5f, "the old speed is forgotten");
    }

    [Fact]
    public async Task RunningSequence_IsStopped_AndNotDrivenAgain()
    {
        var sequence = new Sequence { Name = "seq", Loop = true };
        sequence.ControlPoints.Add(new SequenceControlPoint { Value = 0.7f, DurationMs = 1000 });
        _creations.SetupGet(c => c.Sequences).Returns([sequence]);
        MapButton("s", ControllerButtonType.Sequence, sequence: "seq");

        Tap("s");
        await Wait.UntilAsync(() => _motor.Writes.Any(w => w.Value == 0.7f), "sequence running");

        _rig.Receive("cmd/stop_all", "1");
        var writesAfterStop = _motor.Writes.Length;
        await Task.Delay(250); // five sequence ticks

        _motor.Writes.Length.Should().Be(writesAfterStop, "the sequence must not drive the motor again");
        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public async Task ToggleMacro_IsSwitchedOff()
    {
        MapButton("m", ControllerButtonType.Macro, macro: "t");
        Tap("m");
        await Wait.UntilAsync(() => _motor.MacroCalls.Count == 1, "macro on");

        _rig.Receive("cmd/stop_all", "1");
        await _macros.StopAsync(); // waits for the queued switch-off

        _motor.MacroCalls.Should().Equal(true, false);
    }

    [Fact]
    public async Task AfterAStop_MacrosStillStart_WithoutLeavingThePlayPage()
    {
        MapButton("m", ControllerButtonType.Macro, macro: "t");
        Tap("m");
        await Wait.UntilAsync(() => _motor.MacroCalls.Count == 1, "macro on");

        _rig.Receive("cmd/stop_all", "1");
        await _macros.StopAsync();
        Tap("m");
        await _macros.StopAsync();

        _motor.MacroCalls.Should().Equal(true, false, true, false);
    }

    [Fact]
    public void ThePhysicalGamepad_OfTheSameCreation_IsStoppedToo()
    {
        // documented: a stop is a stop, it also resets the playback shared with a physical controller
        var pad = new ControllerEvent { ControllerId = "Controller 1", EventType = InputDeviceEventType.Axis, EventCode = "LeftX" };
        pad.ControllerActions.Add(new ControllerAction { DeviceId = _motor.Id, Channel = 0, AxisType = ControllerAxisType.Normal, MaxOutputPercent = 100, AxisActiveZonePercent = 100 });
        _play.ActiveProfile = new ControllerProfile();
        _play.ActiveProfile.ControllerEvents.Add(pad);
        _play.ProcessGameControllerEvent(new InputDeviceEventArgs("Controller 1", InputDeviceEventType.Axis, "LeftX", 0.6f));
        _motor.Last(0).Should().Be(0.6f);

        _rig.Receive("cmd/stop_all", "1");

        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public void ManyDevices_AreAllZeroed_EvenWhenOnlyOneIsMapped()
    {
        var other = new RecordingDevice("00:00:00:00:00:02", channels: 4);
        var rig = new ControlRig(true, _motor, other);
        rig.Feature.Start();
        rig.Listen();

        rig.Receive("cmd/stop_all", "1");

        other.Writes.Select(w => w.Channel).Distinct().Should().BeEquivalentTo([0, 1, 2, 3]);
        other.Writes.Should().OnlyContain(w => w.Value == 0f);
        rig.Dispose();
    }

    [Fact]
    public void ADisconnectedDevice_IsSkipped_AndAFailingOneDoesNotStopTheOthers()
    {
        var offline = new RecordingDevice("00:00:00:00:00:03", connected: false);
        var broken = new RecordingDevice("00:00:00:00:00:04") { Failing = true };
        var rig = new ControlRig(true, broken, offline, _motor);
        rig.Feature.Start();

        var exception = Record.Exception(() => rig.Receive("cmd/stop_all", "1"));

        exception.Should().BeNull();
        offline.Writes.Should().BeEmpty();
        _motor.Last(0).Should().Be(0f);
        _motor.Last(1).Should().Be(0f);
        rig.Dispose();
    }

    [Fact]
    public void InputRaisedByOtherCodes_IsHarmlessWithoutAMapping()
    {
        _rig.Receive("input/1/axis/unmapped", "1");
        _rig.Receive("input/1/button/unmapped", "1");

        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void EventsReachTheListener_UnderTheMqttControllerId()
    {
        MapAxis("x", ControllerAxisType.Normal);
        _rig.Receive("input/1/axis/x", "0.4");

        _rig.Events.Should().Equal(("MQTT 1", InputDeviceEventType.Axis, "x", 0.4f));
        List<string> ids = [.. _rig.Events.Select(e => e.Controller).Distinct()];
        ids.Should().Equal("MQTT 1");
    }
}
