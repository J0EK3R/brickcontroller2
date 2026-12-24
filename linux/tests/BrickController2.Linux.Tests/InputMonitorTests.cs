// Tests of the InputMonitor behind the Input page: lazy subscription, live state, log ring buffer, names and export.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.InputDeviceManagement;
using BrickController2.Linux.Input;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;
using BrickController2.Web.Services;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Linux.Tests;

public class InputMonitorTests
{
    private static InputDeviceEventArgs Event(string controller, InputDeviceEventType type, string code, float value)
        => new(controller, type, code, value);

    private static Mock<IInputDevice> Device(string id, string name)
    {
        var device = new Mock<IInputDevice>();
        device.SetupGet(d => d.InputDeviceId).Returns(id);
        device.SetupGet(d => d.Name).Returns(name);
        return device;
    }

    [Fact]
    public void FirstAcquireSubscribesAndLastReleaseUnsubscribes()
    {
        var manager = new Mock<IInputDeviceManagerService>();
        manager.Setup(m => m.GetInputDevices()).Returns([]);
        var monitor = new InputMonitor(manager.Object);

        monitor.Acquire();
        monitor.Acquire();
        manager.VerifyAdd(m => m.InputDeviceEvent += It.IsAny<EventHandler<InputDeviceEventArgs>>(), Times.Once);
        manager.VerifyAdd(m => m.InputDevicesChangedEvent += It.IsAny<EventHandler<InputDeviceChangedEventArgs>>(), Times.Once);

        monitor.Release();
        manager.VerifyRemove(m => m.InputDeviceEvent -= It.IsAny<EventHandler<InputDeviceEventArgs>>(), Times.Never);
        monitor.Release();
        manager.VerifyRemove(m => m.InputDeviceEvent -= It.IsAny<EventHandler<InputDeviceEventArgs>>(), Times.Once);
        monitor.Users.Should().Be(0);

        // an unbalanced release must not go negative or unsubscribe twice
        monitor.Release();
        manager.VerifyRemove(m => m.InputDeviceEvent -= It.IsAny<EventHandler<InputDeviceEventArgs>>(), Times.Once);
    }

    [Fact]
    public void EventsUpdateTheLiveStateAndTheLog()
    {
        var monitor = new InputMonitor(new Mock<IInputDeviceManagerService>().Object);

        monitor.OnEvent(null, Event("Controller 1", InputDeviceEventType.Axis, "X", 0.5f));
        monitor.OnEvent(null, Event("Controller 1", InputDeviceEventType.Axis, "X", -0.25f));
        monitor.OnEvent(null, Event("Controller 2", InputDeviceEventType.Button, "ButtonA", 1f));

        var controllers = monitor.Controllers();
        controllers.Select(c => c.Id).Should().Equal("Controller 1", "Controller 2");
        controllers[0].Values[(InputDeviceEventType.Axis, "X")].Should().Be(-0.25f, "the latest value wins");
        monitor.Log().Select(e => (e.ControllerId, e.Code, e.Value)).Should().Equal(
            ("Controller 1", "X", 0.5f), ("Controller 1", "X", -0.25f), ("Controller 2", "ButtonA", 1f));
        monitor.Log().Select(e => e.Seq).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void LogIsARingBufferAndClearKeepsTheLiveStateAndSequence()
    {
        var monitor = new InputMonitor(new Mock<IInputDeviceManagerService>().Object);
        for (var i = 0; i < InputMonitor.Capacity + 50; i++)
        {
            monitor.OnEvent(null, Event("Controller 1", InputDeviceEventType.Axis, "Y", i % 2));
        }

        var log = monitor.Log();
        log.Should().HaveCount(InputMonitor.Capacity);
        log[0].Seq.Should().Be(51, "the oldest 50 entries were dropped");

        monitor.Clear();
        monitor.Log().Should().BeEmpty();
        monitor.Controllers().Should().ContainSingle();
        monitor.OnEvent(null, Event("Controller 1", InputDeviceEventType.Axis, "Y", 1));
        monitor.Log().Single().Seq.Should().Be(InputMonitor.Capacity + 51, "sequence numbers keep counting");
    }

    [Fact]
    public void ConnectedDevicesAreNamedAndDisconnectedOnesDisappear()
    {
        var monitor = new InputMonitor(new Mock<IInputDeviceManagerService>().Object);
        var pad = Device("Controller 1", "Web gamepad Chrome").Object;

        monitor.OnDevicesChanged(null, new InputDeviceChangedEventArgs(NotifyInputDevicesChangedAction.Connected, pad));
        monitor.Controllers().Should().ContainSingle().Which.Name.Should().Be("Web gamepad Chrome");

        monitor.OnEvent(null, Event("Controller 3", InputDeviceEventType.Button, "ButtonB", 1f));
        monitor.Controllers().Single(c => c.Id == "Controller 3").Name.Should().Be("Controller 3", "unannounced devices show their id");

        monitor.OnDevicesChanged(null, new InputDeviceChangedEventArgs(NotifyInputDevicesChangedAction.Disconnected, pad));
        monitor.Controllers().Select(c => c.Id).Should().Equal("Controller 3");
    }

    [Fact]
    public void ControllersAreOrderedNaturally()
    {
        var monitor = new InputMonitor(new Mock<IInputDeviceManagerService>().Object);
        foreach (var id in new[] { "Controller 10", "Controller 2", "Controller 1" })
        {
            monitor.OnEvent(null, Event(id, InputDeviceEventType.Button, "ButtonA", 1f));
        }

        monitor.Controllers().Select(c => c.Id).Should().Equal("Controller 1", "Controller 2", "Controller 10");
    }

    [Fact]
    public void AcquireNamesDevicesThatAlreadyExist()
    {
        var manager = new Mock<IInputDeviceManagerService>();
        manager.Setup(m => m.GetInputDevices()).Returns([Device("Controller 1", "Existing pad").Object]);
        var monitor = new InputMonitor(manager.Object);

        monitor.Acquire();

        monitor.Controllers().Single().Name.Should().Be("Existing pad");
    }

    [Fact]
    public void ExportWritesOneTabSeparatedLinePerEntry()
    {
        var monitor = new InputMonitor(new Mock<IInputDeviceManagerService>().Object);
        monitor.OnEvent(null, Event("Controller 1", InputDeviceEventType.Axis, "Gas", 0.5f));

        var line = InputMonitor.Export(monitor.Log()).TrimEnd('\n').Split('\t');

        line.Should().HaveCount(5);
        line.Skip(1).Should().Equal("Controller 1", "Axis", "Gas", "0.50");
    }

    [Fact]
    public void RealServiceInitialisesTheWebDevicesOnlyWhileTheMonitorListens()
    {
        // end to end with the real manager: attaching a browser creates its controller only after the first Acquire
        var manager = new InputDeviceManagerService();
        var service = new WebInputDeviceService(manager, Microsoft.Extensions.Logging.Abstractions.NullLogger<WebInputDeviceService>.Instance);
        var monitor = new InputMonitor(manager);

        service.Attach("circuit-1", "Chrome");
        service.HasDevice("circuit-1").Should().BeFalse("nobody listens yet");

        monitor.Acquire();
        service.HasDevice("circuit-1").Should().BeTrue();
        monitor.Controllers().Single().Name.Should().Be("Web gamepad Chrome");

        service.Submit("circuit-1", BrowserGamepadMapper.Map([0.5f, 0, 0, 0], [])).Should().BeTrue();
        monitor.Log().Should().Contain(e => e.Code == "X" && e.Value == 0.5f);

        monitor.Release();
        service.HasDevice("circuit-1").Should().BeFalse();
    }
}
