// Hold state of MqttControlLeases (value kept until a deadline, no heartbeat) with a fake clock.
using System;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public class MqttHoldLeasesTests
{
    private static readonly MqttControlKey X = new(InputDeviceEventType.Axis, "x");
    private static readonly MqttControlKey Y = new(InputDeviceEventType.Axis, "y");
    private static readonly TimeSpan Five = TimeSpan.FromSeconds(5);

    private readonly FakeClock _clock = new();
    private readonly MqttControlLeases _leases;

    public MqttHoldLeasesTests()
    {
        _leases = new MqttControlLeases(_clock);
    }

    [Fact]
    public void AHold_NeedsNoRepetition_AndIsNotAffectedByTheLeaseTimeout()
    {
        _leases.OfferHold(X, neutral: false, Five).Should().Be(MqttLeaseDecision.Accept);

        _clock.Advance(TimeSpan.FromSeconds(4));

        _leases.TryFindExpired(out _).Should().BeFalse("the 2 s lease rule does not apply to a hold");
        _leases.TakeExpiredHolds().Should().BeEmpty();
        _leases.HoldCount.Should().Be(1);
        _leases.ActiveCount.Should().Be(1);
    }

    [Fact]
    public void AHold_EndsAtTheDeadline_AndIsReportedOnce()
    {
        _leases.OfferHold(X, neutral: false, Five);

        _clock.Advance(Five);

        _leases.TakeExpiredHolds().Should().Equal(X);
        _leases.TakeExpiredHolds().Should().BeEmpty();
        _leases.ActiveCount.Should().Be(0);
        _leases.IsBlocked(X).Should().BeFalse("a normal end is not a stop");
    }

    [Fact]
    public void ANewHold_ReplacesTheOldOne_WithoutStacking()
    {
        _leases.OfferHold(X, neutral: false, Five);
        _clock.Advance(TimeSpan.FromSeconds(3));

        _leases.OfferHold(X, neutral: false, Five);
        _clock.Advance(TimeSpan.FromSeconds(3));

        _leases.TakeExpiredHolds().Should().BeEmpty("the new deadline is 5 s after the second message");
        _leases.HoldCount.Should().Be(1);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _leases.TakeExpiredHolds().Should().Equal(X);
    }

    [Fact]
    public void AShorterHold_ReplacesALongerOne()
    {
        _leases.OfferHold(X, neutral: false, TimeSpan.FromSeconds(30));

        _leases.OfferHold(X, neutral: false, TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromSeconds(1));

        _leases.TakeExpiredHolds().Should().Equal(X);
    }

    [Fact]
    public void APlainMessage_ReplacesAHoldByALease_AndAHoldReplacesALease()
    {
        _leases.OfferHold(X, neutral: false, Five);
        _leases.Offer(X, neutral: false);

        _leases.HoldCount.Should().Be(0);
        _leases.ActiveCount.Should().Be(1);
        _clock.Advance(TimeSpan.FromSeconds(3));
        _leases.TryFindExpired(out var expired).Should().BeTrue("it is a 2 s lease now");
        expired.Should().Be(X);

        _leases.OfferHold(X, neutral: false, Five);

        _leases.HoldCount.Should().Be(1);
        _leases.ActiveCount.Should().Be(1);
        _leases.TryFindExpired(out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANeutralValue_EndsTheHoldAtOnce_OnEitherForm(bool holdForm)
    {
        _leases.OfferHold(X, neutral: false, Five);

        var decision = holdForm ? _leases.OfferHold(X, neutral: true, Five) : _leases.Offer(X, neutral: true);

        decision.Should().Be(MqttLeaseDecision.Accept);
        _leases.ActiveCount.Should().Be(0);
        _clock.Advance(Five);
        _leases.TakeExpiredHolds().Should().BeEmpty();
    }

    [Fact]
    public void ABlockedKey_DropsHoldMessages_UntilANeutralValue()
    {
        _leases.Offer(X, neutral: false);
        _leases.BlockAndClear();

        _leases.OfferHold(X, neutral: false, Five).Should().Be(MqttLeaseDecision.Blocked);
        _leases.OfferHold(X, neutral: true, Five).Should().Be(MqttLeaseDecision.Accept);
        _leases.OfferHold(X, neutral: false, Five).Should().Be(MqttLeaseDecision.Accept);
    }

    [Fact]
    public void BlockAndClear_TurnsHoldsIntoBlockedKeys_LikeLeases()
    {
        _leases.OfferHold(X, neutral: false, Five);
        _leases.Offer(Y, neutral: false);

        var held = _leases.BlockAndClear();

        held.Should().BeEquivalentTo([X, Y]);
        _leases.ActiveCount.Should().Be(0);
        _leases.IsBlocked(X).Should().BeTrue();
        _leases.IsBlocked(Y).Should().BeTrue();
        _clock.Advance(Five);
        _leases.TakeExpiredHolds().Should().BeEmpty("the hold is gone");
    }

    [Fact]
    public void Holds_CountAgainstTheLimit_AndAnExistingKeyCanAlwaysBeRefreshed()
    {
        for (var i = 0; i < MqttControlOptions.MaxLeases; i++)
        {
            _leases.OfferHold(new MqttControlKey(InputDeviceEventType.Axis, $"a{i}"), neutral: false, Five).Should().Be(MqttLeaseDecision.Accept);
        }

        _leases.OfferHold(X, neutral: false, Five).Should().Be(MqttLeaseDecision.TooManyKeys);
        _leases.Offer(X, neutral: false).Should().Be(MqttLeaseDecision.TooManyKeys);
        _leases.OfferHold(new MqttControlKey(InputDeviceEventType.Axis, "a0"), neutral: false, Five).Should().Be(MqttLeaseDecision.Accept);
    }

    [Fact]
    public void TheNextDeadline_IsTheNearestOne()
    {
        _leases.TryGetNextHoldDeadline(out _).Should().BeFalse();

        _leases.OfferHold(X, neutral: false, Five);
        _leases.OfferHold(Y, neutral: false, TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromMilliseconds(400));

        _leases.TryGetNextHoldDeadline(out var remaining).Should().BeTrue();
        remaining.Should().Be(TimeSpan.FromMilliseconds(600));
    }

    [Fact]
    public void Reset_ForgetsHolds()
    {
        _leases.OfferHold(X, neutral: false, Five);

        _leases.Reset();

        _leases.ActiveCount.Should().Be(0);
        _leases.TryGetNextHoldDeadline(out _).Should().BeFalse();
    }
}
