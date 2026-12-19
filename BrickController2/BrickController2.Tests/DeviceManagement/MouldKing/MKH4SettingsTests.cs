using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Resources;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Tests of the registered device settings of the MKH4.0 module.
/// </summary>
public class MKH4SettingsTests
{
    private static MKH4 CreateDevice(params NamedSetting[] settings)
        => new("Module", "address", settings, Mock.Of<IDeviceRepository>(), Mock.Of<IBluetoothLEService>());

    [Fact]
    public void Settings_AreRegisteredWithDefaults()
    {
        var device = CreateDevice();

        device.HasSettings.Should().BeTrue();

        var byName = device.CurrentSettings.ToDictionary(s => s.Name);
        byName.Should().HaveCount(4 + 4 * 4);

        byName[MKControlPlusConfig.StallProtectionName].Value.Should().Be(true);
        byName[MKControlPlusConfig.MoveSpeedName].Value.Should().Be(new Percent(62.5f));
        byName[MKControlPlusConfig.MotorStrengthEnabledName].Value.Should().Be(false);
        byName[MKControlPlusConfig.MotorStrengthName].Value.Should().Be(new Percent(100f));
        byName[MKControlPlusConfig.MotorStrengthName].Group.Should().Be(MKControlPlusConfig.MotorStrengthGroupName);

        byName["MKControlPlusLimitEnabledA"].Group.Should().Be("MKControlPlusGroupLimitA");
        byName["MKControlPlusLimitEnabledA"].Value.Should().Be(false);
        byName["MKControlPlusLimitMaxD"].Value.Should().Be(new Percent(17f));
        byName["MKControlPlusLimitMinD"].Group.Should().Be("MKControlPlusGroupLimitD");
    }

    [Fact]
    public void Settings_OnlyBoolPercentAndEnum_SoThePageCanRenderThem()
    {
        var device = CreateDevice();

        device.CurrentSettings.Should().OnlyContain(s => s.IsBoolType || s.IsPercentType || s.IsEnumType);
    }

    [Fact]
    public void Settings_MotorTypePerPort_DefaultsToXLInPortGroup()
    {
        var byName = CreateDevice().CurrentSettings.ToDictionary(s => s.Name);

        foreach (var channel in Enumerable.Range(0, 4))
        {
            var setting = byName[MKControlPlusConfig.MotorTypeName(channel)];
            setting.Type.Should().Be(typeof(MKControlPlusMotorType));
            setting.Value.Should().Be(MKControlPlusMotorType.XL);
            setting.Group.Should().Be(MKControlPlusConfig.LimitGroupName(channel));
        }
    }

    [Fact]
    public async Task AngleToPosition_UsesMotorTypeOfTheChannel_AndFollowsSettingChanges()
    {
        var device = CreateDevice();

        device.AngleToPosition(0, 180).Should().Be(297000);

        // port A becomes an L motor, port B stays XL
        await device.UpdateDeviceSettingsAsync(
            [new NamedSetting { Name = MKControlPlusConfig.MotorTypeName(0), Value = MKControlPlusMotorType.L }]);

        device.AngleToPosition(0, 180).Should().Be(197500);
        device.AngleToPosition(1, 180).Should().Be(297000);
    }

    [Fact]
    public void Settings_StoredValuesAreTakenOver()
    {
        var device = CreateDevice(new NamedSetting { Name = MKControlPlusConfig.StallProtectionName, Value = false });

        device.CurrentSettings.Single(s => s.Name == MKControlPlusConfig.StallProtectionName).Value.Should().Be(false);
    }

    [Theory]
    [InlineData("")]
    [InlineData("de")]
    public void Settings_HaveTranslations(string culture)
    {
        var cultureInfo = new CultureInfo(culture);
        var device = CreateDevice();

        // look at the culture itself (without fallback), the neutral resources must contain all keys as well
        var resourceSet = TranslationResources.ResourceManager.GetResourceSet(cultureInfo, createIfNotExists: true, tryParents: false);
        resourceSet.Should().NotBeNull();

        var keys = device.CurrentSettings.Select(s => s.Name)
            .Concat(device.CurrentSettings.Select(s => s.Group))
            .Where(key => !string.IsNullOrEmpty(key))
            .Distinct();

        foreach (var key in keys)
        {
            resourceSet!.GetString(key).Should().NotBeNullOrEmpty($"the key {key} needs a translation ({culture})");
        }
    }
}
