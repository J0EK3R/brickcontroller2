// Verifies that Autofac can construct MKH4 the way the production device factory does: keyed registration,
// name / address / settings passed as named parameters, no TimeProvider registered.

using Autofac;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Extensions;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Dependency injection of <see cref="MKH4"/>.
/// </summary>
public class MKH4AutofacTests
{
    /// <summary>
    /// The single constructor with its optional time parameter is resolved without a TimeProvider registration.
    /// </summary>
    [Fact]
    public void Resolve_WithoutTimeProvider_CreatesDevice()
    {
        var builder = new ContainerBuilder();
        builder.RegisterDevice<MKH4>(DeviceType.MKH4);
        builder.RegisterInstance(Mock.Of<IDeviceRepository>());
        builder.RegisterInstance(Mock.Of<IBluetoothLEService>());
        using var container = builder.Build();

        // same parameters as the DeviceFactory in DeviceManagementModule
        var device = container.ResolveOptionalKeyed<Device>(DeviceType.MKH4,
            new NamedParameter("name", "Module"),
            new NamedParameter("address", "address"),
            new NamedParameter("deviceData", Array.Empty<byte>()),
            new NamedParameter("settings", Array.Empty<NamedSetting>()));

        device.Should().BeOfType<MKH4>();
        device!.Name.Should().Be("Module");
    }
}
