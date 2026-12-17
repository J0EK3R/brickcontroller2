// Tests of the input device service and the device against a real InputDeviceManagerService.
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

// the control tests make devices apply outputs, which the static output observers see (for example the live value publisher of
// other tests): they run in the observer collection, one class after the other
[Collection("DeviceOutputObservers")]
public class MqttControlServiceTests
{
    [Fact]
    public void ReleaseAll_RaisesTheNeutralValues_AndKeepsTheDevice()
    {
        using var rig = new ControlRig();
        rig.Feature.Start();
        rig.Listen();
        rig.Receive("input/1/axis/x", "0.5");
        rig.Receive("input/1/button/a", "1");

        rig.Service.ReleaseAll();

        rig.ValuesOf("x").Should().Equal(0.5f, 0f);
        rig.ValuesOf("a").Should().Equal(1f, 0f);
        rig.Manager.GetInputDevices().Should().ContainSingle();
    }

    [Fact]
    public void ReleaseAll_WithoutADevice_IsANoOp()
    {
        using var rig = new ControlRig();

        var exception = Record.Exception(rig.Service.ReleaseAll);

        exception.Should().BeNull();
    }

    [Fact]
    public async Task AttachAndTheFirstListener_NeverCreateTwoDevices_AndNeverDeadlock()
    {
        for (var round = 0; round < 200; round++)
        {
            using var rig = new ControlRig();
            rig.Dispatcher.Mode = DispatchMode.Inline;
            var attach = Task.Run(rig.Feature.Start);
            var listen = Task.Run(rig.Listen);

            var finished = Task.WhenAll(attach, listen);
            (await Task.WhenAny(finished, Task.Delay(5000, TestContext.Current.CancellationToken))).Should().BeSameAs(finished, "no deadlock between the feature and the manager");

            rig.Manager.GetInputDevices().OfType<MqttInputDevice>().Should().ContainSingle();
        }
    }

    [Fact]
    public async Task StopAndAListenerLeaving_AtTheSameTime_NeverDeadlock()
    {
        for (var round = 0; round < 200; round++)
        {
            using var rig = new ControlRig();
            rig.Feature.Start();
            rig.Listen();
            var stop = Task.Run(rig.Feature.Stop);
            var leave = Task.Run(rig.StopListening);

            var finished = Task.WhenAll(stop, leave);
            (await Task.WhenAny(finished, Task.Delay(5000, TestContext.Current.CancellationToken))).Should().BeSameAs(finished, "no deadlock");

            rig.Manager.GetInputDevices().Should().BeEmpty();
        }
    }

    [Fact]
    public void TheDevice_DoesNotExistBeforeControlIsActive()
    {
        using var rig = new ControlRig(allowControl: true);
        rig.Listen();

        rig.Service.TryGetDevice(out _).Should().BeFalse();
        rig.Service.Initialize(); // gate still closed
        rig.Service.TryGetDevice(out _).Should().BeFalse();
    }

    [Fact]
    public void Device_Events_AreOfTheMqttController()
    {
        using var rig = new ControlRig();
        rig.Feature.Start();
        rig.Listen();
        rig.Service.TryGetDevice(out var device).Should().BeTrue();

        device!.Offer(InputDeviceEventType.Button, "a", 1f).Should().BeTrue();
        device.Offer(InputDeviceEventType.Button, "a", 1f).Should().BeFalse("unchanged");

        rig.Events.Should().Equal(("MQTT 1", InputDeviceEventType.Button, "a", 1f));
    }
}

public class MqttControlWiringTests
{
    [Fact]
    public void TheStopAllAction_StopsTheRunningPlaybacksOfTheCoreRegistry_ByDefault()
    {
        var stop = new MqttStopAllAction(new Moq.Mock<BrickController2.DeviceManagement.IDeviceManager>().Object, null!, _ => { }, new CapturingLoggerFactory());

        stop.StopPlaybacks.Method.Should().BeSameAs(((System.Action)BrickController2.BusinessLogic.ActivePlayLogics.StopAllOutputs).Method);
    }
}
