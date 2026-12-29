// Tests of the web services: scan, manual connections, play session and the dead-man rule (simulated Bluetooth, real core).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.DeviceManagement;
using BrickController2.Linux.Input;
using BrickController2.Linux.Simulation;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.Web.Services;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Linux.Tests;

public class CircuitRegistryTests
{
    [Fact]
    public void CircuitIsAliveWhileConnectedAndForTheGraceAfterDisconnect()
    {
        var time = new FakeTime();
        var registry = new CircuitRegistry(TimeSpan.FromSeconds(5), time);

        registry.IsAlive("c").Should().BeFalse("unknown circuits are not alive");
        registry.Up("c");
        registry.IsAlive("c").Should().BeTrue();
        registry.Down("c");
        time.Advance(TimeSpan.FromSeconds(4));
        registry.IsAlive("c").Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(2));
        registry.IsAlive("c").Should().BeFalse();

        registry.Up("c");
        registry.IsAlive("c").Should().BeTrue("a reconnect revives the circuit");
        registry.Closed("c");
        registry.IsAlive("c").Should().BeFalse();
    }
}

public class ScanServiceTests
{
    [Fact]
    public async Task ScanRunsOnceStopsOnRequestAndCountsNewDevices()
    {
        var devices = new System.Collections.ObjectModel.ObservableCollection<Device>();
        var manager = new Mock<IDeviceManager>();
        manager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(true);
        manager.SetupGet(m => m.Devices).Returns(devices);
        manager.Setup(m => m.ScanAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken t) =>
        {
            devices.Add(new Mock<Device>("n", "a", null!).Object);
            try
            {
                await Task.Delay(Timeout.Infinite, t);
            }
            catch (OperationCanceledException)
            {
            }

            return true;
        });
        var scan = new ScanService(manager.Object, Mock.Of<Microsoft.Extensions.Logging.ILogger<ScanService>>());

        (await scan.StartAsync()).Should().BeTrue();
        scan.IsScanning.Should().BeTrue();
        (await scan.StartAsync()).Should().BeFalse("only one scan at a time");

        scan.Stop();
        (await Wait.UntilAsync(() => !scan.IsScanning)).Should().BeTrue();
        scan.LastFoundCount.Should().Be(1);
        scan.LastMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task ScanIsRefusedWithAMessageWhenBluetoothIsOff()
    {
        var manager = new Mock<IDeviceManager>();
        manager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(false);
        var scan = new ScanService(manager.Object, Mock.Of<Microsoft.Extensions.Logging.ILogger<ScanService>>());

        (await scan.StartAsync()).Should().BeFalse();

        scan.LastMessage.Should().Contain("Bluetooth");
    }

    [Fact]
    public async Task AutoStopEndsTheScan()
    {
        var manager = new Mock<IDeviceManager>();
        manager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(true);
        manager.SetupGet(m => m.Devices).Returns([]);
        manager.Setup(m => m.ScanAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken t) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, t);
            }
            catch (OperationCanceledException)
            {
            }

            return true;
        });
        var scan = new ScanService(manager.Object, Mock.Of<Microsoft.Extensions.Logging.ILogger<ScanService>>()) { AutoStop = TimeSpan.FromMilliseconds(150) };

        await scan.StartAsync();

        (await Wait.UntilAsync(() => !scan.IsScanning)).Should().BeTrue();
    }
}

[Collection("process-environment")]
public class SimulatedScanTests
{
    [Fact]
    public async Task ScanningTheSimulationAddsTheSBrickAndTheMouldKingModule()
    {
        using var h = await Harness.CreateAsync();
        var scan = h.Container.Resolve<ScanService>();
        var manager = h.Container.Resolve<IDeviceManager>();

        await scan.StartAsync();
        var found = await Wait.UntilAsync(() => manager.Devices.Count >= 2, 10000);
        scan.Stop();

        found.Should().BeTrue();
        manager.Devices.Select(d => d.DeviceType).Should().Contain([DeviceType.SBrick, DeviceType.MK_DIY]);
        (await Wait.UntilAsync(() => !scan.IsScanning)).Should().BeTrue();
    }
}

[Collection("process-environment")]
public class ManualConnectionServiceTests
{
    [Fact]
    public async Task OutputsReachTheDeviceAndDisconnectZeroesThem()
    {
        using var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var manual = h.Container.Resolve<ManualConnectionService>();
        h.Circuits.Up("owner");

        (await manual.ConnectAsync(device, "owner")).Should().Be(DeviceConnectionResult.Ok);
        manual.SetOutput(device, 0, 1f);
        var sim = h.Sim.Devices[device.Address];
        // generous timeout: the output loop runs on a background thread that starves when other test processes load the machine
        (await Wait.UntilAsync(() => sim.Writes.Any(w => w.Data[0] == 0xFE), 20000)).Should().BeTrue("full forward on channel 0");

        await manual.DisconnectAsync(device);

        device.DeviceState.Should().Be(DeviceState.Disconnected);
        manual.IsHeld(device).Should().BeFalse();
    }

    [Fact]
    public async Task IdleConnectionsAreClosed()
    {
        using var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var manual = h.Container.Resolve<ManualConnectionService>();
        manual.IdleTimeout = TimeSpan.FromMilliseconds(200);
        manual.SuperviseInterval = TimeSpan.FromMilliseconds(30);
        h.Circuits.Up("owner");
        await manual.ConnectAsync(device, "owner");

        (await Wait.UntilAsync(() => device.DeviceState == DeviceState.Disconnected)).Should().BeTrue();
        manual.IsHeld(device).Should().BeFalse();
    }

    [Fact]
    public async Task ConnectionsOfAGoneBrowserAreClosed()
    {
        using var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var manual = h.Container.Resolve<ManualConnectionService>();
        manual.SuperviseInterval = TimeSpan.FromMilliseconds(30);
        h.Circuits.Up("owner");
        await manual.ConnectAsync(device, "owner");

        h.Circuits.Closed("owner");

        (await Wait.UntilAsync(() => device.DeviceState == DeviceState.Disconnected)).Should().BeTrue();
    }
}

[Collection("process-environment")]
public class PlaySessionTests
{
    private static IReadOnlyDictionary<(InputDeviceEventType, string), float> Axis(string code, float value)
        => new Dictionary<(InputDeviceEventType, string), float> { [(InputDeviceEventType.Axis, code)] = value };

    private static async Task<(Harness H, PlaySession Session, Device Device, SimulatedGattDevice Sim, Web.Services.CircuitRegistry Circuits, BrickController2.CreationManagement.Creation Creation, BrickController2.CreationManagement.ControllerProfile Profile)> ArrangeAsync()
    {
        var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var (creation, profile) = await h.AddAxisCreationAsync(device);
        h.Circuits.Up("owner");
        return (h, h.Container.Resolve<PlaySession>(), device, null!, h.Circuits, creation, profile);
    }

    [Fact]
    public async Task StickInputDrivesTheDeviceAndStopZeroesAndDisconnects()
    {
        var (h, session, device, _, _, creation, profile) = await ArrangeAsync();
        using var _h = h;
        var input = h.Container.Resolve<WebInputDeviceService>();
        input.Attach("owner", "Chrome");

        (await session.StartAsync("owner", creation, profile)).Should().BeTrue(session.Message);
        session.State.Should().Be(PlayState.Playing);
        session.DeviceStatuses.Should().ContainSingle(s => s.State == DeviceState.Connected);

        input.Submit("owner", Axis("X", 1f)).Should().BeTrue();
        var sim = h.Sim.Devices[device.Address];
        // generous timeout: the output loop runs on a background thread that starves when other test processes load the machine
        (await Wait.UntilAsync(() => sim.Writes.Any(w => w.Data[0] == 0xFE), 20000)).Should().BeTrue("axis X = 1 means full forward on channel 0");
        session.LiveValues.Should().ContainKey("Controller 1 Axis X");

        await session.StopAsync();

        session.State.Should().Be(PlayState.Idle);
        device.DeviceState.Should().Be(DeviceState.Disconnected);
        sim.Writes.Last(w => w.Characteristic == Guid.Parse("489a6ae0-c1ab-4c9c-bdb2-11d373c1b7fb")).Data[0].Should().Be(0x02, "the last output is stopped");
        input.HasDevice("owner").Should().BeFalse("the input device is gone with the last listener");
    }

    [Fact]
    public async Task OnlyOneSessionAtATime()
    {
        var (h, session, _, _, _, creation, profile) = await ArrangeAsync();
        using var _h = h;
        (await session.StartAsync("owner", creation, profile)).Should().BeTrue();

        (await session.StartAsync("owner", creation, profile)).Should().BeFalse();

        session.Message.Should().Contain("already");
        await session.StopAsync();
    }

    [Fact]
    public async Task ClosingTheOwnerBrowserStopsPlayAfterTheGrace()
    {
        var (h, session, device, _, circuits, creation, profile) = await ArrangeAsync();
        using var _h = h;
        await session.StartAsync("owner", creation, profile);

        circuits.Down("owner"); // grace is 250 ms in the harness

        (await Wait.UntilAsync(() => session.State == PlayState.Idle)).Should().BeTrue("dead-man rule");
        session.Message.Should().Contain("browser");
        device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task ABriefReconnectDoesNotStopPlay()
    {
        var (h, session, _, _, circuits, creation, profile) = await ArrangeAsync();
        using var _h = h;
        await session.StartAsync("owner", creation, profile);

        circuits.Down("owner");
        await Task.Delay(100);
        circuits.Up("owner");
        await Task.Delay(500);

        session.State.Should().Be(PlayState.Playing);
        await session.StopAsync();
    }

    [Fact]
    public async Task LosingADeviceStopsPlay()
    {
        var (h, session, device, _, _, creation, profile) = await ArrangeAsync();
        using var _h = h;
        await session.StartAsync("owner", creation, profile);

        h.Sim.Devices[device.Address].SimulateDisconnect();

        (await Wait.UntilAsync(() => session.State == PlayState.Idle)).Should().BeTrue();
        session.Message.Should().Contain("disconnected");
    }

    [Fact]
    public async Task HostShutdownStopsPlay()
    {
        var (h, session, device, _, _, creation, profile) = await ArrangeAsync();
        using var _h = h;
        await session.StartAsync("owner", creation, profile);

        await new ShutdownService(session, h.Container.Resolve<ManualConnectionService>()).StopAsync(CancellationToken.None);

        session.State.Should().Be(PlayState.Idle);
        device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task CreationWithoutActionsOrWithMissingDeviceIsRejectedWithAMessage()
    {
        using var h = await Harness.CreateAsync();
        var session = h.Container.Resolve<PlaySession>();
        var creations = h.Container.Resolve<BrickController2.CreationManagement.ICreationManager>();
        var empty = await creations.AddCreationAsync("Empty");
        var profile = await creations.AddControllerProfileAsync(empty, "P");

        (await session.StartAsync("owner", empty, profile)).Should().BeFalse();
        session.Message.Should().Contain("no controller actions");
        session.State.Should().Be(PlayState.Idle);

        // action that points to a device which does not exist
        var controllerEvent = await creations.AddOrGetControllerEventAsync(profile, "Controller 1", InputDeviceEventType.Axis, "X");
        await creations.AddOrUpdateControllerActionAsync(controllerEvent, "SBrick#FF:FF:FF:FF:FF:FF", 0, false,
            BrickController2.CreationManagement.ControllerButtonType.Normal, BrickController2.CreationManagement.ControllerAxisType.Normal,
            BrickController2.CreationManagement.ControllerAxisCharacteristic.Linear, 100, 100, 0,
            BrickController2.CreationManagement.ChannelOutputType.NormalMotor, 0, 0, 0, string.Empty, string.Empty, default);
        (await session.StartAsync("owner", empty, profile)).Should().BeFalse();
        session.Message.Should().Contain("does not exist");
        session.ValidateCreation(empty).Should().Contain("does not exist");
    }

    [Fact]
    public async Task StartingPlayTakesOverManualConnections()
    {
        var (h, session, device, _, _, creation, profile) = await ArrangeAsync();
        using var _h = h;
        var manual = h.Container.Resolve<ManualConnectionService>();
        await manual.ConnectAsync(device, "owner");

        (await session.StartAsync("owner", creation, profile)).Should().BeTrue(session.Message);

        manual.IsHeld(device).Should().BeFalse();
        device.DeviceState.Should().Be(DeviceState.Connected);
        await session.StopAsync();
    }
}

/// <summary>
/// A device whose <c>PropertyChanged</c> has a subscriber (the MCP device observer and the MQTT publishers do this) must
/// connect, take outputs and disconnect on this host: the change notification must not need the MAUI main thread.
/// </summary>
[Collection("process-environment")]
public class ObservedAdvertisingDeviceTests
{
    [Fact]
    public async Task ConnectSetOutputAndDisconnectWork_WhileSomeoneObservesTheDevice()
    {
        using var h = await Harness.CreateAsync();
        var manager = h.Container.Resolve<IDeviceManager>();
        // MK4 is an advertising device (MK_DIY of the simulation is a GATT device)
        const string address = "Device1";
        await manager.CreateDeviceAsync(DeviceType.MK4, "MK4", address, []);
        var device = manager.GetDeviceById($"MK4#{address}")!;
        var states = new List<DeviceState>();
        // the subscriber is what makes RaisePropertyChanged post to the dispatcher
        device.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Device.DeviceState))
            {
                lock (states)
                {
                    states.Add(device.DeviceState);
                }
            }
        };
        var manual = h.Container.Resolve<ManualConnectionService>();
        h.Circuits.Up("owner");

        (await manual.ConnectAsync(device, "owner")).Should().Be(DeviceConnectionResult.Ok);
        device.DeviceState.Should().Be(DeviceState.Connected);
        manual.SetOutput(device, 0, 1f);
        (await Wait.UntilAsync(() => h.Sim.Advertisers.Any(a => a.Log.Count > 0))).Should().BeTrue("the output reaches the advertiser");

        await manual.DisconnectAsync(device);

        device.DeviceState.Should().Be(DeviceState.Disconnected);
        (await Wait.UntilAsync(() =>
        {
            lock (states)
            {
                return states.Contains(DeviceState.Connected) && states.Contains(DeviceState.Disconnected);
            }
        })).Should().BeTrue("the observer was told about both states");
    }
}
