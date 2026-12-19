// Verifies that Autofac can construct MKH6 the way the production device factory does (see MKH4AutofacTests).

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
/// Dependency injection and labels of <see cref="MKH6"/>.
/// </summary>
public class MKH6AutofacTests
{
    /// <summary>
    /// The device is resolved by its DeviceType key without a TimeProvider registration.
    /// </summary>
    [Fact]
    public void Resolve_WithoutTimeProvider_CreatesDevice()
    {
        var builder = new ContainerBuilder();
        builder.RegisterDevice<MKH6>(DeviceType.MKH6);
        builder.RegisterInstance(Mock.Of<IDeviceRepository>());
        builder.RegisterInstance(Mock.Of<IBluetoothLEService>());
        using var container = builder.Build();

        var device = container.ResolveOptionalKeyed<Device>(DeviceType.MKH6,
            new NamedParameter("name", "YX-0227X6"),
            new NamedParameter("address", "address"),
            new NamedParameter("deviceData", Array.Empty<byte>()),
            new NamedParameter("settings", Array.Empty<NamedSetting>()));

        device.Should().BeOfType<MKH6>();
        device!.DeviceType.Should().Be(DeviceType.MKH6);
        device.NumberOfChannels.Should().Be(6);
    }
}
