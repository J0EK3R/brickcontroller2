// The stop-all of the control source seen by the output observers (MQTT channel values, other output observers): after a stop they must
// show 0, and the same value afterwards must be reported again. Uses the static observer registry, so the class runs in the
// observer collection; the stop does not touch the static playback registry (see MqttStopAllAction.StopPlaybacks).
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

[Collection("DeviceOutputObservers")]
public sealed class MqttControlObserverTests : System.IDisposable
{
    private readonly RecordingDevice _motor = new("00:00:00:00:00:01");
    private readonly ControlRig _rig;
    private readonly Mock<ICreationManager> _creations = new();
    private readonly SequencePlayer _sequences;
    private readonly PlayLogic _play;

    public MqttControlObserverTests()
    {
        _rig = new ControlRig(true, _motor);
        _creations.SetupGet(c => c.Sequences).Returns([]);
        _sequences = new SequencePlayer(_rig.DeviceManager);
        _play = new PlayLogic(_creations.Object, _rig.DeviceManager, _sequences, new MacroPlayer(NullLogger<MacroPlayer>.Instance));
        _rig.Stop.StopPlaybacks = _play.StopAllOutputs;
        _rig.Manager.InputDeviceEvent += (_, e) => _play.ProcessGameControllerEvent(e);
        _rig.Feature.Start();
        _rig.Listen();
        _play.ActiveProfile = new ControllerProfile();
    }

    public void Dispose()
    {
        _sequences.StopPlayer();
        _rig.Dispose();
    }

    private void Map(InputDeviceEventType type, string code, ControllerAction action)
    {
        var controllerEvent = new ControllerEvent { ControllerId = "MQTT 1", EventType = type, EventCode = code };
        controllerEvent.ControllerActions.Add(action);
        _play.ActiveProfile!.ControllerEvents.Add(controllerEvent);
    }

    private ControllerAction Action() => new() { DeviceId = _motor.Id, Channel = 0, MaxOutputPercent = 100, AxisActiveZonePercent = 100 };

    // Records what the output observers (MQTT channel values, other output observers) are told about the test device.
    private sealed class ObserverRecorder(Device device) : IDeviceOutputObserver
    {
        public List<(int Channel, float Value)> Calls { get; } = [];

        public void OnOutputChanged(Device source, int channel, float value)
        {
            if (ReferenceEquals(source, device))
            {
                lock (Calls) { Calls.Add((channel, value)); }
            }
        }
    }

    [Fact]
    public void StopAll_IsSeenByTheOutputObservers_AndTheSameValueIsReportedAgainAfterwards()
    {
        Map(InputDeviceEventType.Axis, "x", Action());
        var recorder = new ObserverRecorder(_motor);
        using var registration = DeviceOutputObservers.Add(recorder);
        _rig.Receive("input/1/axis/x", "0.8");
        recorder.Calls.Should().Equal((0, 0.8f));

        _rig.Receive("cmd/stop_all", "1");
        recorder.Calls.Where(c => c.Channel == 0).Last().Value.Should().Be(0f, "the observers must not keep showing the old speed");

        _rig.Receive("input/1/axis/x", "0"); // the held axis is blocked until it is neutral
        _rig.Receive("input/1/axis/x", "0.8");
        recorder.Calls.Where(c => c.Channel == 0).Last().Value.Should().Be(0.8f, "the same value after a stop is a change again");
    }

    [Fact]
    public async Task StopAll_OfARunningSequence_IsSeenByTheOutputObservers()
    {
        var sequence = new Sequence { Name = "seq", Loop = true };
        sequence.ControlPoints.Add(new SequenceControlPoint { Value = 0.7f, DurationMs = 1000 });
        _creations.SetupGet(c => c.Sequences).Returns([sequence]);
        var sequenceAction = Action();
        sequenceAction.ButtonType = ControllerButtonType.Sequence;
        sequenceAction.SequenceName = "seq";
        Map(InputDeviceEventType.Button, "s", sequenceAction);
        // the sequence timer only: StartPlay would register this playback in the static registry, where the stop of
        // other tests (other collections run in parallel) could reach it
        _sequences.StartPlayer();
        var recorder = new ObserverRecorder(_motor);
        using var registration = DeviceOutputObservers.Add(recorder);
        _rig.Receive("input/1/button/s", "1");
        _rig.Receive("input/1/button/s", "0");
        await Wait.UntilAsync(() => recorder.Calls.Any(c => c.Value == 0.7f), "sequence running");

        _rig.Receive("cmd/stop_all", "1");
        await Task.Delay(250);

        recorder.Calls.Where(c => c.Channel == 0).Last().Value.Should().Be(0f);
    }
}
