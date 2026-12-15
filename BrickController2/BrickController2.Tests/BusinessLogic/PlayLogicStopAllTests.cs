// Tests of PlayLogic.StopAllOutputs with the real SequencePlayer and MacroPlayer and a mocked device: the stop-all
// zeroes the outputs, stops sequences and toggle macros and forgets the latched state of the controller actions.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.Macros;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BrickController2.Tests.BusinessLogic;

// StartPlay/StopPlay use the static ActivePlayLogics registry
[Collection("ActivePlayLogics")]
public class PlayLogicStopAllTests
{
    private const string Controller = "pad";

    private readonly Mock<ICreationManager> _creationManager = new();
    private readonly Mock<IDeviceManager> _deviceManager = new();
    private readonly Mock<Device> _device1 = new("FakeDevice1", "00:00:00:00:00:01", Mock.Of<IDeviceRepository>());
    private readonly Mock<Device> _device2 = new("FakeDevice2", "00:00:00:00:00:02", Mock.Of<IDeviceRepository>());
    private readonly SequencePlayer _sequencePlayer;
    private readonly MacroPlayer _macroPlayer = new(NullLogger<MacroPlayer>.Instance);
    private readonly PlayLogic _playLogic;
    private readonly ConcurrentQueue<(int Channel, float Value)> _writes1 = new();

    public PlayLogicStopAllTests()
    {
        _creationManager.SetupGet(cm => cm.Sequences).Returns([]);
        _device1.SetupGet(d => d.AccelarationStep).Returns(0.1f);
        _device1.Setup(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>())).Callback<int, float>((c, v) => _writes1.Enqueue((c, v)));
        _deviceManager.Setup(dm => dm.GetDeviceById("d1")).Returns(_device1.Object);
        _deviceManager.Setup(dm => dm.GetDeviceById("d2")).Returns(_device2.Object);
        _sequencePlayer = new SequencePlayer(_deviceManager.Object);
        _playLogic = new PlayLogic(_creationManager.Object, _deviceManager.Object, _sequencePlayer, _macroPlayer);
    }

    [Fact]
    public void StopAllOutputs_ZeroesEveryChannelOfTheActiveProfileOnce()
    {
        _playLogic.ActiveProfile = Profile(
            Button("A", Action("d1", 0)),
            Button("B", Action("d1", 0), Action("d1", 2)),
            Button("C", Action("d2", 1)));

        _playLogic.StopAllOutputs();

        _device1.Verify(d => d.SetOutput(0, 0f), Times.Once);
        _device1.Verify(d => d.SetOutput(2, 0f), Times.Once);
        _device2.Verify(d => d.SetOutput(1, 0f), Times.Once);
    }

    [Fact]
    public void StopAllOutputs_ReadsTheProfileAgain_WhenItIsEditedWhileItIsCopied()
    {
        var profile = Profile(Button("A", Action("d1", 0), Action("d2", 1)));
        var flaky = new FlakyCollection(failures: 2);
        foreach (var controllerEvent in profile.ControllerEvents)
        {
            flaky.Add(controllerEvent);
        }

        profile.ControllerEvents = flaky;
        _playLogic.ActiveProfile = profile;

        var exception = Record.Exception(_playLogic.StopAllOutputs);

        exception.Should().BeNull();
        _device1.Verify(d => d.SetOutput(0, 0f), Times.Once);
        _device2.Verify(d => d.SetOutput(1, 0f), Times.Once);
    }

    [Fact]
    public void StopAllOutputs_StillResetsTheState_WhenTheProfileCannotBeReadAtAll()
    {
        var profile = Profile(Button("A", Action("d1", 0, ControllerButtonType.SimpleToggle)));
        _playLogic.ActiveProfile = profile;
        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f)); // toggle on
        var broken = new FlakyCollection(failures: int.MaxValue);
        broken.Add(profile.ControllerEvents[0]);
        profile.ControllerEvents = broken;
        _writes1.Clear();

        var exception = Record.Exception(_playLogic.StopAllOutputs);
        profile.ControllerEvents = new System.Collections.ObjectModel.ObservableCollection<ControllerEvent>(broken.Inner); // editing is over
        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));

        exception.Should().BeNull();
        _writes1.ToArray().Should().Equal((0, 1f)); // nothing was zeroed (profile unreadable), but the next press switches on again
    }

    [Fact]
    public void StopAllOutputs_DoesNothing_WithoutActiveProfile()
    {
        var exception = Record.Exception(_playLogic.StopAllOutputs);

        exception.Should().BeNull();
        _device1.Verify(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>()), Times.Never);
    }

    [Fact]
    public void StopAllOutputs_ContinuesWithTheOtherDevices_WhenOneThrows()
    {
        _device1.Setup(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>())).Throws<InvalidOperationException>();
        _playLogic.ActiveProfile = Profile(Button("A", Action("d1", 0), Action("d2", 1)));

        var exception = Record.Exception(_playLogic.StopAllOutputs);

        exception.Should().BeNull();
        _device2.Verify(d => d.SetOutput(1, 0f), Times.Once);
    }

    [Fact]
    public void StopAllOutputs_ResetsToggleButton_SoTheNextPressSwitchesTheMotorOn()
    {
        _playLogic.ActiveProfile = Profile(Button("A", Action("d1", 0, ControllerButtonType.SimpleToggle)));

        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f)); // on
        _playLogic.StopAllOutputs();
        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f)); // on again, not "off"

        _writes1.ToArray().Should().Equal((0, 1f), (0, 0f), (0, 1f));
    }

    [Fact]
    public void StopAllOutputs_RestartsAcceleratorButtonFromZero()
    {
        _playLogic.ActiveProfile = Profile(Button("A", Action("d1", 0, ControllerButtonType.Accelerator)));

        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
        _playLogic.StopAllOutputs();
        _writes1.Clear();
        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));

        var written = _writes1.ToArray();
        written.Should().HaveCount(1);
        written[0].Value.Should().BeApproximately(0.1f, 0.0001f);
    }

    [Fact]
    public void StopAllOutputs_ForgetsTheAxisValuesThatAreSummedPerChannel()
    {
        _playLogic.ActiveProfile = Profile(Axis("X", Action("d1", 0)), Axis("Y", Action("d1", 0)));

        _playLogic.ProcessGameControllerEvent(AxisEvent("X", 0.8f));
        _playLogic.StopAllOutputs();
        _writes1.Clear();
        _playLogic.ProcessGameControllerEvent(AxisEvent("Y", 0.5f));

        // without the reset the stale X value (0.8) would be added: 1.0 instead of 0.5
        _writes1.ToArray().Should().Equal((0, 0.5f));
    }

    [Fact]
    public async Task StopAllOutputs_StopsARunningSequence_AndDoesNotDriveItAgain()
    {
        var sequence = new Sequence { Name = "seq", Loop = true };
        sequence.ControlPoints.Add(new SequenceControlPoint { Value = 0.7f, DurationMs = 1000 });
        _creationManager.SetupGet(cm => cm.Sequences).Returns([sequence]);
        var action = Action("d1", 0, ControllerButtonType.Sequence);
        action.SequenceName = "seq";
        _playLogic.ActiveProfile = Profile(Button("A", action));
        _playLogic.StartPlay();
        try
        {
            _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
            await WaitUntilAsync(() => _writes1.ToArray().Contains((0, 0.7f)));

            _playLogic.StopAllOutputs();
            var countAfterStop = _writes1.Count;
            await Task.Delay(250, TestContext.Current.CancellationToken); // five player ticks

            _writes1.Count.Should().Be(countAfterStop, "the sequence must not be re-driven");
            _writes1.ToArray()[^1].Should().Be((0, 0f));
        }
        finally
        {
            _playLogic.StopPlay();
        }
    }

    [Fact]
    public async Task StopAllOutputs_SwitchesAToggleMacroOff()
    {
        var calls = new ConcurrentQueue<bool?>();
        _device1.SetupGet(d => d.AvailableMacros).Returns([new MacroDescriptor("t", "key", MacroScope.Channel, MacroKind.Toggle)]);
        _device1.Setup(d => d.ExecuteMacroAsync(It.IsAny<MacroInvocation>(), It.IsAny<CancellationToken>()))
            .Callback<MacroInvocation, CancellationToken>((i, _) => calls.Enqueue(i.IsActive))
            .ReturnsAsync(true);
        var macro = Action("d1", 0, ControllerButtonType.Macro);
        macro.MacroId = "t";
        _playLogic.ActiveProfile = Profile(Button("A", macro));

        _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
        _playLogic.StopAllOutputs();
        await _macroPlayer.StopAsync(); // waits for the queued switch-off

        calls.ToArray().Should().Equal(true, false);
        // macro actions have no output value: nothing is written for them
        _device1.Verify(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>()), Times.Never);
    }

    [Fact]
    public async Task StopAllOutputs_LeavesThePlaybackUsable_ToggleMacroCanBeSwitchedOnAgain()
    {
        var calls = new ConcurrentQueue<bool?>();
        SetupMacroDevice(calls, MacroKind.Toggle);
        var macro = Action("d1", 0, ControllerButtonType.Macro);
        macro.MacroId = "m";
        _playLogic.ActiveProfile = Profile(Button("A", macro));
        _playLogic.StartPlay();
        try
        {
            _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
            _playLogic.StopAllOutputs();
            await _macroPlayer.StopAsync();

            _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
            await _macroPlayer.StopAsync();

            // on, off by the stop, on again (switched off a last time by the StopAsync above)
            calls.ToArray().Should().Equal(true, false, true, false);
        }
        finally
        {
            _playLogic.StopPlay();
        }
    }

    [Fact]
    public async Task StopAllOutputs_LeavesThePlaybackUsable_AxisMacroAndOneShotStillRun()
    {
        var calls = new ConcurrentQueue<bool?>();
        SetupMacroDevice(calls, MacroKind.Toggle);
        var axisMacro = Action("d1", 0);
        axisMacro.AxisType = ControllerAxisType.Macro;
        axisMacro.MacroId = "m";
        _playLogic.ActiveProfile = Profile(Axis("X", axisMacro));
        _playLogic.StartPlay();
        try
        {
            _playLogic.ProcessGameControllerEvent(AxisEvent("X", 0.9f)); // on
            _playLogic.StopAllOutputs();                                  // off, trigger state forgotten
            await _macroPlayer.StopAsync();
            _playLogic.ProcessGameControllerEvent(AxisEvent("X", 0.9f)); // crosses the threshold again: on
            await _macroPlayer.StopAsync();

            calls.ToArray().Should().Equal(true, false, true, false);
        }
        finally
        {
            _playLogic.StopPlay();
        }
    }

    [Fact]
    public async Task StopAllOutputs_LeavesThePlaybackUsable_OneShotMacroStillRuns()
    {
        var calls = new ConcurrentQueue<bool?>();
        SetupMacroDevice(calls, MacroKind.OneShot);
        var macro = Action("d1", 0, ControllerButtonType.Macro);
        macro.MacroId = "m";
        _playLogic.ActiveProfile = Profile(Button("A", macro));
        _playLogic.StartPlay();
        try
        {
            _playLogic.StopAllOutputs();
            await _macroPlayer.StopAsync();
            _playLogic.ProcessGameControllerEvent(ButtonEvent("A", 1f));
            await _macroPlayer.StopAsync();

            calls.Should().ContainSingle();
        }
        finally
        {
            _playLogic.StopPlay();
        }
    }

    [Fact]
    public void StopAllOutputs_ReachesTheStartedPlayback_ThroughTheRegistry()
    {
        _playLogic.ActiveProfile = Profile(Button("A", Action("d1", 0)));
        _playLogic.StartPlay();
        try
        {
            ActivePlayLogics.StopAllOutputs();

            _device1.Verify(d => d.SetOutput(0, 0f), Times.Once);
        }
        finally
        {
            _playLogic.StopPlay();
        }
    }

    [Fact]
    public void StopPlay_UnregistersThePlayback()
    {
        _playLogic.ActiveProfile = Profile(Button("A", Action("d1", 0)));
        _playLogic.StartPlay();
        _playLogic.StartPlay(); // starting twice must not register twice
        _playLogic.StopPlay();
        _device1.Invocations.Clear();

        ActivePlayLogics.StopAllOutputs();

        _device1.Verify(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>()), Times.Never);
    }

    [Fact]
    public async Task StopAllOutputs_RunsSafelyWhileEventsAreProcessedOnAnotherThread()
    {
        _playLogic.ActiveProfile = Profile(Axis("X", Action("d1", 0)), Button("A", Action("d1", 1, ControllerButtonType.SimpleToggle)));
        using var stop = new CancellationTokenSource();
        var events = Task.Run(() =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                _playLogic.ProcessGameControllerEvent(AxisEvent("X", (i % 10) / 10f));
                _playLogic.ProcessGameControllerEvent(ButtonEvent("A", i % 2));
            }
        }, TestContext.Current.CancellationToken);

        var exceptions = new List<Exception>();
        for (var i = 0; i < 500; i++)
        {
            var exception = Record.Exception(_playLogic.StopAllOutputs);
            if (exception is not null)
            {
                exceptions.Add(exception);
            }
        }

        await stop.CancelAsync();
        await events; // rethrows an exception of the event loop
        exceptions.Should().BeEmpty();
    }

    // ---- helpers ----

    // A collection whose snapshot (ToArray) fails like one taken while another thread edits it.
    private sealed class FlakyCollection(int failures) : System.Collections.ObjectModel.ObservableCollection<ControllerEvent>, ICollection<ControllerEvent>
    {
        private int _failuresLeft = failures;

        public IEnumerable<ControllerEvent> Inner => this.Select(e => e);

        void ICollection<ControllerEvent>.CopyTo(ControllerEvent[] array, int arrayIndex)
        {
            if (_failuresLeft > 0)
            {
                _failuresLeft--;
                throw new InvalidOperationException("collection was modified");
            }

            Items.CopyTo(array, arrayIndex);
        }
    }

    // a device that supports one macro "m" (channel scope) and records the requested state of each execution
    private void SetupMacroDevice(ConcurrentQueue<bool?> calls, MacroKind kind)
    {
        _device1.SetupGet(d => d.AvailableMacros).Returns([new MacroDescriptor("m", "key", MacroScope.Channel, kind)]);
        _device1.Setup(d => d.ExecuteMacroAsync(It.IsAny<MacroInvocation>(), It.IsAny<CancellationToken>()))
            .Callback<MacroInvocation, CancellationToken>((i, _) => calls.Enqueue(i.IsActive))
            .ReturnsAsync(true);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition must become true");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private static ControllerAction Action(string deviceId, int channel, ControllerButtonType buttonType = ControllerButtonType.Normal) => new()
    {
        DeviceId = deviceId,
        Channel = channel,
        ButtonType = buttonType,
        MaxOutputPercent = 100,
        AxisActiveZonePercent = 100,
    };

    private static ControllerEvent Button(string code, params ControllerAction[] actions) => Event(InputDeviceEventType.Button, code, actions);

    private static ControllerEvent Axis(string code, params ControllerAction[] actions) => Event(InputDeviceEventType.Axis, code, actions);

    private static ControllerEvent Event(InputDeviceEventType type, string code, ControllerAction[] actions)
    {
        var controllerEvent = new ControllerEvent { ControllerId = Controller, EventType = type, EventCode = code };
        foreach (var action in actions)
        {
            controllerEvent.ControllerActions.Add(action);
        }

        return controllerEvent;
    }

    private static ControllerProfile Profile(params ControllerEvent[] events)
    {
        var profile = new ControllerProfile();
        foreach (var controllerEvent in events)
        {
            profile.ControllerEvents.Add(controllerEvent);
        }

        return profile;
    }

    private static InputDeviceEventArgs ButtonEvent(string code, float value) => new(Controller, InputDeviceEventType.Button, code, value);

    private static InputDeviceEventArgs AxisEvent(string code, float value) => new(Controller, InputDeviceEventType.Axis, code, value);
}
