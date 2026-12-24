using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.BusinessLogic;
using BrickController2.InputDeviceManagement;
using BrickController2.Linux.Composition;
using Autofac;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

public class SpikeTests
{
    [Fact]
    public async System.Threading.Tasks.Task Resolves()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bc2-" + System.Guid.NewGuid());
        System.IO.Directory.CreateDirectory(dir);
        System.Environment.SetEnvironmentVariable("XDG_DATA_HOME", dir);
        using var c = HostComposition.Build(new LinuxHostOptions { DataDirectory = dir, Simulate = true });
        var dm = c.Resolve<IDeviceManager>();
        await dm.LoadDevicesAsync();
        var cm = c.Resolve<ICreationManager>();
        await cm.LoadCreationsAndSequencesAsync();
        c.Resolve<IPlayLogic>().Should().NotBeNull();
        c.Resolve<IInputDeviceManagerService>().Should().NotBeNull();
    }
}
