// Composition tests: the unchanged core resolves and runs on Linux with the platform module (M0 spike, kept as regression).
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.InputDeviceManagement;
using BrickController2.Linux.Composition;
using BrickController2.Linux.Simulation;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.UI.Services.AppIdentifier;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

[Collection("process-environment")]
public class CompositionTests
{
    [Fact]
    public async Task CoreServicesResolveAndLoadWithoutMaui()
    {
        using var h = await Harness.CreateAsync();

        h.Container.Resolve<IDeviceManager>().Should().NotBeNull();
        h.Container.Resolve<ICreationManager>().Should().NotBeNull();
        h.Container.Resolve<IPlayLogic>().Should().NotBeNull();
        h.Container.Resolve<IInputDeviceManagerService>().Should().NotBeNull();
        h.Container.Resolve<IBluetoothLEService>().Should().BeOfType<SimulatedBluetoothLEService>();
    }

    [Fact]
    public async Task DatabasesLiveInTheDataFolder()
    {
        using var h = await Harness.CreateAsync();
        await h.Container.Resolve<ICreationManager>().AddCreationAsync("X");

        var files = Directory.GetFiles(Environment.GetEnvironmentVariable("XDG_DATA_HOME")!).Select(Path.GetFileName).ToList();
        files.Should().Contain("creations.db3").And.Contain("devices.db3");
    }

    [Fact]
    public async Task AppIdentifierIsStableAcrossRestarts()
    {
        using var h = await Harness.CreateAsync();
        var first = h.Container.Resolve<IAppIdentifierService>().GetAppId(4).ToArray();

        h.Container.Resolve<IAppIdentifierService>().GetAppId(4).ToArray().Should().Equal(first);
        // the id is persisted in preferences.json, so a new service instance reads the same value
        var prefs = new BrickController2.Linux.Platform.JsonPreferencesService(Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME")!, "preferences.json"));
        new AppIdentifierService(prefs).GetAppId(4).ToArray().Should().Equal(first);
    }

    [Fact]
    public async Task DevicesAndCreationsSurviveARestart()
    {
        string address;
        using (var h = await Harness.CreateAsync())
        {
            var device = await h.AddSBrickAsync();
            await h.AddAxisCreationAsync(device);
            address = device.Address;
            // keep the folder: copy to a second folder is not needed, the same XDG folder is reused below
            var second = HostComposition.Build(new LinuxHostOptions
            {
                DataDirectory = Environment.GetEnvironmentVariable("XDG_DATA_HOME")!,
                Simulate = true,
            });
            await second.Resolve<IDeviceManager>().LoadDevicesAsync();
            await second.Resolve<ICreationManager>().LoadCreationsAndSequencesAsync();

            second.Resolve<IDeviceManager>().Devices.Should().ContainSingle(d => d.Address == address);
            var creation = second.Resolve<ICreationManager>().Creations.Should().ContainSingle().Subject;
            creation.ControllerProfiles.Single().ControllerEvents.Single().ControllerActions.Should().HaveCount(1);
            second.Dispose();
        }
    }
}
