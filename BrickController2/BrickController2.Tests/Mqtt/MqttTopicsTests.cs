using BrickController2.Mqtt.Publishing;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Golden strings of the topic contract (plan 105, section 4).
/// </summary>
public class MqttTopicsTests
{
    [Fact]
    public void Builders_ProduceTheContractTopics()
    {
        var topics = new MqttTopics();
        topics.SetPrefix("bc2/desktop-4f2a");

        topics.Status.Should().Be("bc2/desktop-4f2a/status");
        topics.Info.Should().Be("bc2/desktop-4f2a/info");
        topics.Devices.Should().Be("bc2/desktop-4f2a/devices");
        topics.DeviceState("mk6_aabbccddeeff").Should().Be("bc2/desktop-4f2a/device/mk6_aabbccddeeff/state");
        topics.DeviceBattery("x").Should().Be("bc2/desktop-4f2a/device/x/battery");
        topics.DeviceType("x").Should().Be("bc2/desktop-4f2a/device/x/type");
        topics.DeviceInfo("x").Should().Be("bc2/desktop-4f2a/device/x/info");
        topics.Log("warn").Should().Be("bc2/desktop-4f2a/log/warn");
    }

    [Fact]
    public void SetPrefix_TrimsTrailingSlashes()
    {
        var topics = new MqttTopics();
        topics.SetPrefix("home/lego//");

        topics.Prefix.Should().Be("home/lego");
        topics.Status.Should().Be("home/lego/status");
    }

    [Theory]
    [InlineData("bc2/desktop", true)]
    [InlineData("bc2", true)]
    [InlineData("bc2/desktop/", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("/bc2", false)]
    [InlineData("bc2/#", false)]
    [InlineData("bc2/+/x", false)]
    [InlineData("bc2//x", false)]
    [InlineData("/", false)]
    public void IsValidPrefix_FollowsTheRules(string? prefix, bool expected)
        => MqttTopics.IsValidPrefix(prefix).Should().Be(expected);

    [Theory]
    [InlineData("DESKTOP-4F2A", "bc2/desktop-4f2a")]
    [InlineData("Jörg's Phone (2)", "bc2/j-rg-s-phone-2")]
    [InlineData("", "bc2/device")]
    [InlineData("###", "bc2/device")]
    public void DefaultPrefix_IsSanitized(string name, string expected)
        => MqttTopics.DefaultPrefix(name).Should().Be(expected);

    [Theory]
    [InlineData("MK6#AA:BB:CC:DD:EE:FF", "mk6_aabbccddeeff")]
    [InlineData("SBrick#00:07:80:AB", "sbrick_000780ab")]
    [InlineData("Device#a b/c+d", "device_a-b-c-d")]
    public void ToTopicId_ReplacesHashRemovesColonsAndSanitizes(string id, string expected)
        => MqttTopics.ToTopicId(id).Should().Be(expected);
}
