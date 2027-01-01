// Tests of the MKH6.0 hub (six ports): registered settings for ports A-F, the settings snapshot with six
// channels, and a connect against the scripted fake hub that drives port F. The shared connect / retry /
// keep-alive logic is covered by the MKH4 tests, because both hubs run the same code (MKControlPlusBase).

using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using BrickController2.Resources;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Six port behaviour of <see cref="MKH6"/>.
/// </summary>
public class MKH6HubTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static MKH6 CreateDevice(IBluetoothLEService? ble = null, TimeProvider? time = null)
        => new("YX-0227X6", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), ble ?? Mock.Of<IBluetoothLEService>(), time);

    [Fact]
    public void Device_HasSixChannelsAndTypeMKH6()
    {
        var device = CreateDevice();

        device.DeviceType.Should().Be(DeviceType.MKH6);
        device.NumberOfChannels.Should().Be(6);
    }

    [Fact]
    public void Settings_SixPortGroupsAreRegistered()
    {
        var byName = CreateDevice().CurrentSettings.ToDictionary(s => s.Name);

        // 4 general settings and 4 settings for each of the six ports
        byName.Should().HaveCount(4 + 4 * 6);
        foreach (var channel in Enumerable.Range(0, 6))
        {
            byName[MKControlPlusConfig.MotorTypeName(channel)].Group.Should().Be(MKControlPlusConfig.LimitGroupName(channel));
        }

        byName.Should().ContainKey("MKControlPlusLimitMaxF");
        byName["MKControlPlusLimitEnabledE"].Group.Should().Be("MKControlPlusGroupLimitE");
    }

    [Theory]
    [InlineData("")]
    [InlineData("de")]
    public void Settings_HaveTranslations_ForAllSixPorts(string culture)
    {
        var resourceSet = TranslationResources.ResourceManager.GetResourceSet(new CultureInfo(culture), createIfNotExists: true, tryParents: false);
        resourceSet.Should().NotBeNull();

        var settings = CreateDevice().CurrentSettings;
        var keys = settings.Select(s => s.Name).Concat(settings.Select(s => s.Group)).Where(k => !string.IsNullOrEmpty(k)).Distinct();

        foreach (var key in keys)
        {
            resourceSet!.GetString(key).Should().NotBeNullOrEmpty($"the key {key} needs a translation ({culture})");
        }
    }

    [Fact]
    public void Config_WithSixChannels_HasSixLimitsAndFlags()
    {
        var config = MKControlPlusConfig.FromSettings([], channelCount: 6);

        config.Limits.Should().HaveCount(6);
        config.MotorTypes.Should().HaveCount(6);
        config.ChannelFlags.Should().Equal('0', '0', '0', '0', '0', '0');
    }

    [Fact]
    public async Task Connect_ThenOutputOnPortF_WritesSixPortSpeedMessage()
    {
        var time = new ManualTimeProvider();
        var hub = new FakeMkh4Hub(_ => new FakeLinkScript());
        var device = CreateDevice(hub, time);
        hub.StateProbe = () => device.DeviceState;

        var connect = device.ConnectAsync(false, _ => { }, Array.Empty<ChannelConfiguration>(), true, false, TestToken);
        var watch = Stopwatch.StartNew();
        while (!connect.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestToken);
        }

        (await connect).Should().Be(DeviceConnectionResult.Ok);

        // the output loop starts with the all-zero message (6 items of flag digit + 4 hex digits = 35 characters)
        (await hub.Links[0].FirstSpeedMessage.WaitAsync(TimeSpan.FromSeconds(30), TestToken)).Should().Be("T1E4000000000000000000000000000000W");

        // port F (channel 5) at full speed: the value is in the last item
        device.SetOutput(5, 1f);
        watch.Restart();
        while (!hub.Links[0].Writes.Contains("T1E4000000000000000000000000007FFFW") && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            time.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(1, TestToken);
        }

        hub.Links[0].Writes.Should().Contain("T1E4000000000000000000000000007FFFW");

        // the setup asked for the hardware version and the motor mask like for the MKH4.0
        hub.Links[0].Writes.Should().Contain(["T00EW", "T00CW"]);
    }
}
