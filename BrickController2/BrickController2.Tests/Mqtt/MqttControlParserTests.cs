// Tests of the pure parts of the control source: parser, leases and rate limiter.
using System;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public class MqttControlParserTests
{
    private const string P = "bc2/pc";

    private static MqttControlParse Parse(string suffix, string payload) => MqttControlParser.Parse(P, $"{P}/{suffix}", payload);

    [Theory]
    [InlineData("1", 1f)]
    [InlineData("0", 0f)]
    [InlineData("true", 1f)]
    [InlineData("FALSE", 0f)]
    [InlineData("On", 1f)]
    [InlineData("off", 0f)]
    [InlineData("Pressed", 1f)]
    [InlineData("released", 0f)]
    [InlineData("DOWN", 1f)]
    [InlineData("up", 0f)]
    [InlineData("  1\n", 1f)]
    [InlineData("0.51", 1f)]
    [InlineData("0.5", 0f)]
    [InlineData("0.2", 0f)]
    [InlineData("-3", 0f)]
    [InlineData("2", 1f)]
    [InlineData("1e0", 1f)]
    public void Button_PayloadForms(string payload, float expected)
    {
        var result = Parse("input/1/button/A.Plus", payload);

        result.Kind.Should().Be(MqttControlKind.Button);
        result.EventType.Should().Be(InputDeviceEventType.Button);
        result.Code.Should().Be("A.Plus");
        result.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData("0.25", 0.25f)]
    [InlineData("-0.25", -0.25f)]
    [InlineData(".5", 0.5f)]
    [InlineData("5e-1", 0.5f)]
    [InlineData(" 0.5 ", 0.5f)]
    [InlineData("1", 1f)]
    [InlineData("-1", -1f)]
    [InlineData("1.7", 1f)]
    [InlineData("-9", -1f)]
    [InlineData("0.97", 1f)]
    [InlineData("-0.97", -1f)]
    [InlineData("0.04", 0f)]
    [InlineData("-0.04", 0f)]
    [InlineData("0", 0f)]
    public void Axis_ValuesAreClampedAndSnapped(string payload, float expected)
    {
        var result = Parse("input/1/axis/x", payload);

        result.Kind.Should().Be(MqttControlKind.Axis);
        result.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1,5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e999")]
    [InlineData("0x10")]
    [InlineData("1 2")]
    [InlineData("1;")]
    public void Axis_InvalidPayloads(string payload)
    {
        var result = Parse("input/1/axis/x", payload);

        result.Kind.Should().Be(MqttControlKind.Invalid);
        result.Rejection.Should().Be(MqttControlRejection.InvalidValue);
    }

    [Theory]
    [InlineData("")]
    [InlineData("maybe")]
    [InlineData("NaN")]
    [InlineData("1,5")]
    public void Button_InvalidPayloads(string payload)
    {
        Parse("input/1/button/a", payload).Rejection.Should().Be(MqttControlRejection.InvalidValue);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("Home")]
    [InlineData("A.Plus")]
    [InlineData("left-stick_x")]
    [InlineData("0123456789012345678901234567890a")] // 32 characters
    public void Codes_Valid(string code)
    {
        Parse($"input/1/axis/{code}", "1").Kind.Should().Be(MqttControlKind.Axis);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("+")]
    [InlineData("a b")]
    [InlineData("a$")]
    [InlineData("ä")]
    [InlineData("a\0")]
    [InlineData("01234567890123456789012345678901a")] // 33 characters
    public void Codes_Invalid(string code)
    {
        Parse($"input/1/axis/{code}", "1").Rejection.Should().Be(MqttControlRejection.InvalidCode);
    }

    [Fact]
    public void Commands_AreRecognised_WhateverThePayload()
    {
        Parse("cmd/stop_all", string.Empty).Kind.Should().Be(MqttControlKind.StopAll);
        Parse("cmd/stop_all", "anything").Kind.Should().Be(MqttControlKind.StopAll);
        Parse("cmd/refresh", "1").Kind.Should().Be(MqttControlKind.Refresh);
        Parse("cmd/reboot", "1").Rejection.Should().Be(MqttControlRejection.UnknownTopic);
        Parse("cmd/stop_all/x", "1").Rejection.Should().Be(MqttControlRejection.UnknownTopic);
    }

    [Theory]
    [InlineData("1", 1f)]
    [InlineData("", 1f)]
    [InlineData("hello", 1f)]
    [InlineData("0", 0f)]
    [InlineData(" OFF ", 0f)]
    public void Heartbeat_Payloads(string payload, float expected)
    {
        var result = Parse("input/1/alive", payload);

        result.Kind.Should().Be(MqttControlKind.Alive);
        result.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData("input/2/axis/x")]
    [InlineData("input/0/axis/x")]
    [InlineData("input/01/axis/x")]
    [InlineData("input//axis/x")]
    [InlineData("input/1x/axis/x")]
    public void OtherControllers_AreRejected(string suffix)
    {
        Parse(suffix, "1").Rejection.Should().Be(MqttControlRejection.WrongController);
    }

    [Theory]
    [InlineData("input/1")]
    [InlineData("input/1/axis")]
    [InlineData("input/1/stick/x")]
    [InlineData("input/1/axis/x/y")]
    [InlineData("input/1/alive/x")]
    [InlineData("status")]
    [InlineData("device/mk6/state")]
    public void UnknownTopics_AreRejected(string suffix)
    {
        Parse(suffix, "1").Rejection.Should().Be(MqttControlRejection.UnknownTopic);
    }

    [Theory]
    [InlineData("other/input/1/axis/x")]
    [InlineData("bc2/pcx/input/1/axis/x")]
    [InlineData("bc2/pc")]
    [InlineData("bc2/pc/")]
    [InlineData("")]
    public void ForeignPrefix_IsRejected(string topic)
    {
        MqttControlParser.Parse(P, topic, "1").Rejection.Should().Be(MqttControlRejection.WrongPrefix);
    }
}

public class MqttControlLeasesTests
{
    private static readonly MqttControlKey X = new(InputDeviceEventType.Axis, "x");
    private static readonly MqttControlKey Y = new(InputDeviceEventType.Axis, "y");

    private readonly FakeClock _clock = new();
    private readonly MqttControlLeases _leases;

    public MqttControlLeasesTests()
    {
        _leases = new MqttControlLeases(_clock);
    }

    [Fact]
    public void ALease_ExpiresAfterMoreThanTheTimeout()
    {
        _leases.Offer(X, neutral: false).Should().Be(MqttLeaseDecision.Accept);

        _clock.Advance(TimeSpan.FromMilliseconds(2000));
        _leases.TryFindExpired(out _).Should().BeFalse();

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        _leases.TryFindExpired(out var key).Should().BeTrue();
        key.Should().Be(X);
    }

    [Fact]
    public void ARepeatedValue_RefreshesOnlyItsOwnLease()
    {
        _leases.Offer(X, false);
        _leases.Offer(Y, false);

        _clock.Advance(TimeSpan.FromMilliseconds(1500));
        _leases.Offer(Y, false);
        _clock.Advance(TimeSpan.FromMilliseconds(1000));

        _leases.TryFindExpired(out var key).Should().BeTrue();
        key.Should().Be(X);
    }

    [Fact]
    public void ANeutralValue_RemovesTheLease()
    {
        _leases.Offer(X, false);
        _leases.Offer(X, true);

        _clock.Advance(TimeSpan.FromSeconds(10));

        _leases.TryFindExpired(out _).Should().BeFalse();
        _leases.ActiveCount.Should().Be(0);
    }

    [Fact]
    public void BlockAndClear_BlocksHeldKeys_UntilTheyAreNeutral_NeverByTime()
    {
        _leases.Offer(X, false);
        _leases.BlockAndClear().Should().Equal(X);

        _clock.Advance(TimeSpan.FromHours(1));
        _leases.Offer(X, false).Should().Be(MqttLeaseDecision.Blocked);
        _leases.Offer(Y, false).Should().Be(MqttLeaseDecision.Accept, "only the keys that were held are blocked");

        _leases.Offer(X, true).Should().Be(MqttLeaseDecision.Accept);
        _leases.Offer(X, false).Should().Be(MqttLeaseDecision.Accept);
    }

    [Fact]
    public void BlockedKeys_AreCapped()
    {
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < MqttControlOptions.MaxLeases; i++)
            {
                _leases.Offer(new MqttControlKey(InputDeviceEventType.Axis, $"r{round}k{i}"), false);
            }

            _leases.BlockAndClear();
        }

        _leases.BlockedCount.Should().Be(MqttControlOptions.MaxBlocked);
    }

    [Fact]
    public void TheNumberOfHeldKeys_IsCapped_ButKnownKeysStillWork()
    {
        for (var i = 0; i < MqttControlOptions.MaxLeases; i++)
        {
            _leases.Offer(new MqttControlKey(InputDeviceEventType.Axis, $"k{i}"), false).Should().Be(MqttLeaseDecision.Accept);
        }

        _leases.Offer(X, false).Should().Be(MqttLeaseDecision.TooManyKeys);
        _leases.Offer(new MqttControlKey(InputDeviceEventType.Axis, "k0"), false).Should().Be(MqttLeaseDecision.Accept);
    }

    [Fact]
    public void ButtonsAndAxesWithTheSameCode_AreDifferentKeys()
    {
        _leases.Offer(new MqttControlKey(InputDeviceEventType.Axis, "a"), false);
        _leases.BlockAndClear();

        _leases.Offer(new MqttControlKey(InputDeviceEventType.Button, "a"), false).Should().Be(MqttLeaseDecision.Accept);
    }

    [Fact]
    public void TheSessionLease_ExpiresOnlyWhenArmed_AndIsDisarmedByAStop()
    {
        _clock.Advance(TimeSpan.FromSeconds(10));
        _leases.SessionExpired().Should().BeFalse("never armed");

        _leases.BeatSession();
        _clock.Advance(TimeSpan.FromMilliseconds(2001));
        _leases.SessionExpired().Should().BeTrue();

        _leases.BlockAndClear();
        _leases.SessionExpired().Should().BeFalse();
        _leases.SessionArmed.Should().BeFalse();
    }

    [Fact]
    public void Reset_ForgetsEverything()
    {
        _leases.Offer(X, false);
        _leases.BlockAndClear();
        _leases.BeatSession();

        _leases.Reset();

        _leases.Offer(X, false).Should().Be(MqttLeaseDecision.Accept);
        _leases.BlockedCount.Should().Be(0);
        _leases.SessionArmed.Should().BeFalse();
    }
}

public class MqttRateLimiterTests
{
    [Fact]
    public void TheBurstIsAllowed_ThenTheRateApplies()
    {
        var clock = new FakeClock();
        var limiter = new MqttRateLimiter(clock, 10);

        for (var i = 0; i < 10; i++)
        {
            limiter.TryTake().Should().BeTrue();
        }

        limiter.TryTake().Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(100)); // one token
        limiter.TryTake().Should().BeTrue();
        limiter.TryTake().Should().BeFalse();
    }

    [Fact]
    public void TheBucketNeverHoldsMoreThanTheBurst()
    {
        var clock = new FakeClock();
        var limiter = new MqttRateLimiter(clock, 5);
        clock.Advance(TimeSpan.FromHours(1));

        var taken = 0;
        while (limiter.TryTake())
        {
            taken++;
        }

        taken.Should().Be(5);
    }
}
