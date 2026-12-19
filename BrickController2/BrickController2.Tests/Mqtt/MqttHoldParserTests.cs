// Parser of the hold topics: input/1/axis/<code>/hold and input/1/button/<code>/hold with a JSON payload.
using System;
using System.Text;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public class MqttHoldParserTests
{
    private const string P = "bc2/pc";

    private static MqttControlParse Parse(string suffix, string payload) => MqttControlParser.Parse(P, $"{P}/{suffix}", payload);

    [Fact]
    public void AxisHold_ReadsValueAndSeconds()
    {
        var result = Parse("input/1/axis/x/hold", "{\"value\":0.8,\"seconds\":5}");

        result.Kind.Should().Be(MqttControlKind.Axis);
        result.EventType.Should().Be(InputDeviceEventType.Axis);
        result.Code.Should().Be("x");
        result.Value.Should().Be(0.8f);
        result.HoldSeconds.Should().Be(5);
        result.IsHold.Should().BeTrue();
    }

    [Theory]
    [InlineData("{\"value\":3,\"seconds\":1}", 1f)]
    [InlineData("{\"value\":-3,\"seconds\":1}", -1f)]
    [InlineData("{\"value\":0.97,\"seconds\":1}", 1f)]
    [InlineData("{\"value\":0.04,\"seconds\":1}", 0f)]
    public void AxisHold_IsClampedAndSnappedLikeThePlainForm(string payload, float expected)
        => Parse("input/1/axis/x/hold", payload).Value.Should().Be(expected);

    [Theory]
    [InlineData("{\"seconds\":1}", 1f)]
    [InlineData("{\"value\":1,\"seconds\":0.2}", 1f)]
    [InlineData("{\"value\":0.6,\"seconds\":1}", 1f)]
    [InlineData("{\"value\":0.5,\"seconds\":1}", 0f)]
    [InlineData("{\"value\":0,\"seconds\":1}", 0f)]
    [InlineData("{\"value\":true,\"seconds\":1}", 1f)]
    [InlineData("{\"value\":false,\"seconds\":1}", 0f)]
    public void ButtonHold_ValueIsOptional_AndPressedAboveTheThreshold(string payload, float expected)
    {
        var result = Parse("input/1/button/A.Plus/hold", payload);

        result.Kind.Should().Be(MqttControlKind.Button);
        result.Code.Should().Be("A.Plus");
        result.Value.Should().Be(expected);
        result.IsHold.Should().BeTrue();
    }

    [Fact]
    public void Seconds_AreReturnedUnclamped_TheFeatureClampsThem()
        => Parse("input/1/axis/x/hold", "{\"value\":1,\"seconds\":3600}").HoldSeconds.Should().Be(3600);

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("{}")]
    [InlineData("{\"value\":1}")]
    [InlineData("{\"value\":1,\"seconds\":0}")]
    [InlineData("{\"value\":1,\"seconds\":-2}")]
    [InlineData("{\"value\":1,\"seconds\":\"5\"}")]
    [InlineData("{\"value\":1,\"seconds\":null}")]
    [InlineData("{\"value\":\"1\",\"seconds\":5}")]
    [InlineData("{\"value\":true,\"seconds\":5}")]
    [InlineData("{\"seconds\":5}")]
    [InlineData("{\"value\":1,\"seconds\":1e999}")]
    public void AxisHold_InvalidPayloads_AreRejected(string payload)
    {
        var result = Parse("input/1/axis/x/hold", payload);

        result.Kind.Should().Be(MqttControlKind.Invalid);
        result.Rejection.Should().Be(MqttControlRejection.InvalidValue);
        result.IsHold.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"value\":1}")]
    [InlineData("{\"value\":1,\"seconds\":0}")]
    [InlineData("{\"value\":\"x\",\"seconds\":1}")]
    public void ButtonHold_InvalidPayloads_AreRejected(string payload)
        => Parse("input/1/button/a/hold", payload).Rejection.Should().Be(MqttControlRejection.InvalidValue);

    [Fact]
    public void APayloadOverTheLimit_IsRejected()
    {
        var payload = "{\"value\":1,\"seconds\":1,\"pad\":\"" + new string('x', 300) + "\"}";

        Encoding.UTF8.GetByteCount(payload).Should().BeGreaterThan(MqttControlParser.MaxHoldPayloadBytes);
        Parse("input/1/axis/x/hold", payload).Rejection.Should().Be(MqttControlRejection.InvalidValue);
    }

    [Fact]
    public void AnAxisNamedHold_IsTheThreeSegmentForm_NotAHold()
    {
        var plain = Parse("input/1/axis/hold", "0.5");
        var hold = Parse("input/1/axis/hold/hold", "{\"value\":0.5,\"seconds\":2}");

        plain.Code.Should().Be("hold");
        plain.IsHold.Should().BeFalse();
        hold.Code.Should().Be("hold");
        hold.IsHold.Should().BeTrue();
    }

    [Theory]
    [InlineData("input/1/axis/x/hold/more")]
    [InlineData("input/1/axis/x/other")]
    [InlineData("input/1/alive/hold")]
    public void OtherFourSegmentTopics_AreUnknown(string suffix)
        => Parse(suffix, "{\"value\":1,\"seconds\":1}").Rejection.Should().Be(MqttControlRejection.UnknownTopic);

    [Fact]
    public void TheCodeRulesApplyToHoldTopics()
    {
        Parse("input/1/axis/bad code/hold", "{\"value\":1,\"seconds\":1}").Rejection.Should().Be(MqttControlRejection.InvalidCode);
        Parse($"input/1/axis/{new string('a', 33)}/hold", "{\"value\":1,\"seconds\":1}").Rejection.Should().Be(MqttControlRejection.InvalidCode);
        Parse("input/2/axis/x/hold", "{\"value\":1,\"seconds\":1}").Rejection.Should().Be(MqttControlRejection.WrongController);
    }

    [Fact]
    public void PlainForms_AreUnchanged()
    {
        var result = Parse("input/1/axis/x", "0.5");

        result.IsHold.Should().BeFalse();
        result.Value.Should().Be(0.5f);
    }
}
