// Tests of the device type -> manufacturer / readable model table used for the Home Assistant device registry.
using System;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Publishing;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Covers the table of <see cref="DeviceTypeNames"/>: every real device type is mapped, the types of other branches by name only.
/// </summary>
public class MqttDeviceTypeNamesTests
{
    [Fact]
    public void EveryDeviceTypeExceptUnknown_IsMapped()
    {
        foreach (var type in Enum.GetValues<DeviceType>())
        {
            if (type == DeviceType.Unknown)
            {
                continue;
            }

            DeviceTypeNames.Manufacturer(type.ToString()).Should().NotBe("BrickController2", $"{type} needs a manufacturer");
            DeviceTypeNames.Model(type.ToString()).Should().NotBeNullOrEmpty();
        }
    }

    [Theory]
    [InlineData("MK4", "Mould King", "MK 4.0")]
    [InlineData("MK_DIY", "Mould King", "MK DIY")]
    [InlineData("TechnicHub", "LEGO", "Technic Hub")]
    [InlineData("SBrickLight", "SBrick", "SBrick Light")]
    [InlineData("JieStarSCM8", "JieStar", "SCM 8")]
    [InlineData("PowerBoxMBattery", "PowerBox", "M Battery")]
    [InlineData("MKH4", "Mould King", "MKH 4.0")]
    [InlineData("MKH6", "Mould King", "MKH 6.0")]
    public void KnownNames_GiveManufacturerAndModel(string name, string manufacturer, string model)
    {
        DeviceTypeNames.Manufacturer(name).Should().Be(manufacturer);
        DeviceTypeNames.Model(name).Should().Be(model);
    }

    [Fact]
    public void UnknownNames_FallBackToTheEnumNameAndTheApp()
    {
        DeviceTypeNames.Manufacturer("FutureHub").Should().Be("BrickController2");
        DeviceTypeNames.Model("FutureHub").Should().Be("FutureHub");
    }
}
