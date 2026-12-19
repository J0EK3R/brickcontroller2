using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Settings;
using FluentAssertions;
using System.Collections.Generic;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Tests of the settings snapshot of the MKH4.0 module (defaults, stored values, change detection).
/// </summary>
public class MKControlPlusConfigTests
{
    private static NamedSetting Setting(string name, object value) => new() { Name = name, Value = value };

    [Fact]
    public void FromSettings_Empty_UsesDocumentedDefaults()
    {
        var config = MKControlPlusConfig.FromSettings([]);

        config.StallProtection.Should().BeTrue();
        config.MoveSpeed.Should().Be(0.625f);
        config.MotorStrengthEnabled.Should().BeFalse();
        config.MotorStrength.Should().Be(100);
        config.Limits.Should().HaveCount(4);
        config.Limits.Should().OnlyContain(limit => !limit.Enabled);
        config.ChannelFlags.Should().Equal('0', '0', '0', '0');
    }

    [Fact]
    public void FromSettings_StoredValues_AreTakenOver()
    {
        // values as they come back from JSON: double/long instead of Percent
        var settings = new List<NamedSetting>
        {
            Setting(MKControlPlusConfig.StallProtectionName, false),
            Setting(MKControlPlusConfig.MoveSpeedName, 50.0),
            Setting(MKControlPlusConfig.MotorStrengthEnabledName, true),
            Setting(MKControlPlusConfig.MotorStrengthName, 50L),
            Setting(MKControlPlusConfig.LimitEnabledName(1), true),
            Setting(MKControlPlusConfig.LimitMaxName(1), 17.0),
            Setting(MKControlPlusConfig.LimitMinName(1), new Percent(10f)),
        };

        var config = MKControlPlusConfig.FromSettings(settings);

        config.StallProtection.Should().BeFalse();
        config.MoveSpeed.Should().Be(0.5f);
        config.MotorStrengthEnabled.Should().BeTrue();
        config.MotorStrength.Should().Be(50);
        config.Limits[1].Should().Be(new MKControlPlusChannelLimit(true, -59400, 100980));
        config.Limits[0].Enabled.Should().BeFalse();
        config.ChannelFlags.Should().Equal('0', '1', '0', '0');
    }

    [Theory]
    [InlineData(0f, 0)]
    [InlineData(17f, 100980)]
    [InlineData(100f, 594000)]
    [InlineData(-5f, 0)]
    [InlineData(250f, 594000)]
    [InlineData(1f, 5940)]
    public void PercentToUnits_ClampsAndScales(float percent, int expected)
    {
        MKControlPlusConfig.PercentToUnits(percent, MKControlPlusMotorType.XL).Should().Be(expected);
    }

    [Theory]
    [InlineData(MKControlPlusMotorType.L, 0f, 0)]
    [InlineData(MKControlPlusMotorType.L, 1f, 3950)]
    [InlineData(MKControlPlusMotorType.L, 17f, 67150)]
    [InlineData(MKControlPlusMotorType.L, 100f, 395000)]
    [InlineData(MKControlPlusMotorType.L, 250f, 395000)]
    [InlineData(MKControlPlusMotorType.M, 0f, 0)]
    [InlineData(MKControlPlusMotorType.M, 1f, 3950)]
    [InlineData(MKControlPlusMotorType.M, 17f, 67150)]
    [InlineData(MKControlPlusMotorType.M, 100f, 395000)]
    [InlineData(MKControlPlusMotorType.M, 250f, 395000)]
    public void PercentToUnits_LAndM_UseTurnOf395000(MKControlPlusMotorType type, float percent, int expected)
    {
        MKControlPlusConfig.PercentToUnits(percent, type).Should().Be(expected);
    }

    [Fact]
    public void MotorParameters_AreSeparatePerType()
    {
        MKControlPlusMotorParameters.For(MKControlPlusMotorType.XL).UnitsPerTurn.Should().Be(594000);
        MKControlPlusMotorParameters.For(MKControlPlusMotorType.L).UnitsPerTurn.Should().Be(395000);
        MKControlPlusMotorParameters.For(MKControlPlusMotorType.M).UnitsPerTurn.Should().Be(395000);
        MKControlPlusMotorParameters.For(MKControlPlusMotorType.XL).UnitsPerPercent.Should().Be(5940.0);
        MKControlPlusMotorParameters.For((MKControlPlusMotorType)99).Should().Be(MKControlPlusMotorParameters.XL);
    }

    [Fact]
    public void UnitsPerDegree_DependsOnMotorType()
    {
        MKControlPlusConfig.UnitsPerDegree(MKControlPlusMotorType.XL).Should().Be(1650.0);
        MKControlPlusConfig.UnitsPerDegree(MKControlPlusMotorType.L).Should().BeApproximately(1097.22, 0.01);
        MKControlPlusConfig.UnitsPerDegree(MKControlPlusMotorType.M).Should().BeApproximately(1097.22, 0.01);
    }

    [Fact]
    public void FromSettings_Empty_UsesXLForAllChannels()
    {
        var config = MKControlPlusConfig.FromSettings([]);

        config.MotorTypes.Should().Equal(MKControlPlusMotorType.XL, MKControlPlusMotorType.XL, MKControlPlusMotorType.XL, MKControlPlusMotorType.XL);
        config.Limits.Should().OnlyContain(limit => limit.MinUnits == -100980 && limit.MaxUnits == 100980);
    }

    [Fact]
    public void FromSettings_MotorTypePerChannel_ScalesLimits()
    {
        var config = MKControlPlusConfig.FromSettings(
        [
            Setting(MKControlPlusConfig.MotorTypeName(0), 1L), // port A: L (as stored by JSON)
            Setting(MKControlPlusConfig.LimitEnabledName(0), true),
            Setting(MKControlPlusConfig.LimitEnabledName(1), true),
        ]);

        config.Limits[0].Should().Be(new MKControlPlusChannelLimit(true, -67150, 67150));
        config.Limits[1].Should().Be(new MKControlPlusChannelLimit(true, -100980, 100980));
        config.UnitsPerDegree(0).Should().BeApproximately(1097.22, 0.01);
        config.UnitsPerDegree(1).Should().Be(1650.0);
    }

    [Fact]
    public void GetValue_MotorType_ConvertsStoredNumbers()
    {
        Setting("x", 1).GetValue(MKControlPlusMotorType.XL).Should().Be(MKControlPlusMotorType.L);
        Setting("x", 1L).GetValue(MKControlPlusMotorType.XL).Should().Be(MKControlPlusMotorType.L);
        Setting("x", 2).GetValue(MKControlPlusMotorType.XL).Should().Be(MKControlPlusMotorType.M);
        Setting("x", 2L).GetValue(MKControlPlusMotorType.XL).Should().Be(MKControlPlusMotorType.M);
        Setting("x", 7).GetValue(MKControlPlusMotorType.XL).Should().Be(MKControlPlusMotorType.XL);
    }

    [Fact]
    public void GetChanges_MotorType_ListsOnlyAffectedEnabledChannel()
    {
        var enabled = new[] { Setting(MKControlPlusConfig.LimitEnabledName(0), true), Setting(MKControlPlusConfig.LimitEnabledName(1), true) };
        var oldConfig = MKControlPlusConfig.FromSettings(enabled);
        var newConfig = MKControlPlusConfig.FromSettings([.. enabled, Setting(MKControlPlusConfig.MotorTypeName(0), 1)]);

        MKControlPlusConfig.GetChanges(oldConfig, newConfig).LimitChannels.Should().Equal(0);

        // limits of the channel not enabled: nothing to send
        var noLimits = MKControlPlusConfig.FromSettings([Setting(MKControlPlusConfig.MotorTypeName(0), 1)]);
        MKControlPlusConfig.GetChanges(MKControlPlusConfig.FromSettings([]), noLimits).IsEmpty.Should().BeTrue();
    }

    [Theory]
    [InlineData(62.5f, 0.625f)]
    [InlineData(0f, 0.01f)]
    [InlineData(100f, 1f)]
    public void PercentToMoveSpeed_HasMinimumOfOnePercent(float percent, float expected)
    {
        MKControlPlusConfig.PercentToMoveSpeed(percent).Should().Be(expected);
    }

    [Fact]
    public void GetChanges_SameConfig_IsEmpty()
    {
        var config = MKControlPlusConfig.FromSettings([]);

        MKControlPlusConfig.GetChanges(config, MKControlPlusConfig.FromSettings([])).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void GetChanges_StallProtection()
    {
        var oldConfig = MKControlPlusConfig.FromSettings([]);
        var newConfig = MKControlPlusConfig.FromSettings([Setting(MKControlPlusConfig.StallProtectionName, false)]);

        var changes = MKControlPlusConfig.GetChanges(oldConfig, newConfig);

        changes.StallProtection.Should().BeTrue();
        changes.MotorStrength.Should().BeFalse();
        changes.LimitChannels.Should().BeEmpty();
    }

    [Fact]
    public void GetChanges_MoveSpeedOnly_SendsNothing()
    {
        var oldConfig = MKControlPlusConfig.FromSettings([]);
        var newConfig = MKControlPlusConfig.FromSettings([Setting(MKControlPlusConfig.MoveSpeedName, 30.0)]);

        MKControlPlusConfig.GetChanges(oldConfig, newConfig).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void GetChanges_MotorStrength_OnlyWhenEnabled()
    {
        var disabled = MKControlPlusConfig.FromSettings([Setting(MKControlPlusConfig.MotorStrengthName, 20.0)]);
        var enabled = MKControlPlusConfig.FromSettings([Setting(MKControlPlusConfig.MotorStrengthEnabledName, true), Setting(MKControlPlusConfig.MotorStrengthName, 20.0)]);
        var enabledOther = MKControlPlusConfig.FromSettings([Setting(MKControlPlusConfig.MotorStrengthEnabledName, true), Setting(MKControlPlusConfig.MotorStrengthName, 30.0)]);

        // value changed, but not enabled: nothing to send
        MKControlPlusConfig.GetChanges(MKControlPlusConfig.FromSettings([]), disabled).MotorStrength.Should().BeFalse();

        // switched on and value changed while on: send
        MKControlPlusConfig.GetChanges(disabled, enabled).MotorStrength.Should().BeTrue();
        MKControlPlusConfig.GetChanges(enabled, enabledOther).MotorStrength.Should().BeTrue();

        // switched off: nothing is sent, the module keeps its state
        MKControlPlusConfig.GetChanges(enabled, disabled).MotorStrength.Should().BeFalse();
    }

    [Fact]
    public void GetChanges_Limits_OnlyEnabledChangedChannels()
    {
        var oldConfig = MKControlPlusConfig.FromSettings([Setting(MKControlPlusConfig.LimitEnabledName(0), true)]);
        var newConfig = MKControlPlusConfig.FromSettings(
        [
            Setting(MKControlPlusConfig.LimitEnabledName(0), true),
            Setting(MKControlPlusConfig.LimitMaxName(0), 20.0), // channel A changed
            Setting(MKControlPlusConfig.LimitMaxName(1), 20.0), // channel B changed but not enabled
            Setting(MKControlPlusConfig.LimitEnabledName(2), true), // channel C switched on
        ]);

        MKControlPlusConfig.GetChanges(oldConfig, newConfig).LimitChannels.Should().Equal(0, 2);

        // switching a limit off sends nothing
        MKControlPlusConfig.GetChanges(newConfig, MKControlPlusConfig.FromSettings([])).LimitChannels.Should().BeEmpty();
    }
}
