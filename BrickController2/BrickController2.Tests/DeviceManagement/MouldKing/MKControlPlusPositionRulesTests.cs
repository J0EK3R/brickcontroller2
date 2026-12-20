// Unit tests of the pure state machine of the MKH6.0 position rules (no BLE, fake clock).

using BrickController2.DeviceManagement.MouldKing;
using FluentAssertions;
using System;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// <see cref="MKControlPlusPositionRules"/>: reference of the last port, pre-telegram, move estimate, gap and deferral.
/// </summary>
public class MKControlPlusPositionRulesTests
{
    /// <summary>
    /// Encoder units per degree of the XL motor (default), used for every channel.
    /// </summary>
    private const double UnitsPerDegree = 1650;

    /// <summary>
    /// Index of the last port of a six port hub (port F).
    /// </summary>
    private const int F = 5;

    private readonly ManualTimeProvider _time = new();

    private MKControlPlusPositionRules CreateRules() => new(_time, 6, F);

    /// <summary>
    /// Builds a target array with only port F set.
    /// </summary>
    private static int?[] OnlyF(int? target)
    {
        var targets = new int?[6];
        targets[F] = target;
        return targets;
    }

    /// <summary>
    /// Reports a real position message with the given targets.
    /// </summary>
    private static void WriteReal(MKControlPlusPositionRules rules, int?[] targets)
        => rules.NoteThreeWritten(targets, false, _ => UnitsPerDegree, 0.625f);

    [Fact]
    public void UnknownReference_NeedsPreTelegram()
    {
        CreateRules().NeedsPreTelegram(OnlyF(1000), UnitsPerDegree).Should().BeTrue();
    }

    [Fact]
    public void IdleLastPort_NeverNeedsPreTelegram_AndKeepsTheReference()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(10000));

        var otherPortOnly = new int?[6];
        otherPortOnly[0] = 500;
        rules.NeedsPreTelegram(otherPortOnly, UnitsPerDegree).Should().BeFalse();
        WriteReal(rules, otherPortOnly);

        // the reference is still 10000: a lower target needs the pre-telegram, a much higher one does not
        rules.NeedsPreTelegram(OnlyF(5000), UnitsPerDegree).Should().BeTrue();
        rules.NeedsPreTelegram(OnlyF(20000), UnitsPerDegree).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, true)]        // lower
    [InlineData(10000, false)]   // unchanged (re-sent with a change on another port)
    [InlineData(10001, true)]    // higher, but within the margin
    [InlineData(12309, true)]    // 2309 units above: still inside 1.4 degrees = 2310 units
    [InlineData(12310, true)]    // exactly at the margin: not higher by MORE than the margin
    [InlineData(12311, false)]   // beyond the margin
    [InlineData(40000, false)]   // clearly higher
    public void KnownReference_PreTelegramOnlyWhenNotClearlyHigher(int target, bool expected)
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(10000));

        rules.NeedsPreTelegram(OnlyF(target), UnitsPerDegree).Should().Be(expected);
    }

    [Fact]
    public void Reference_IsOnlyAdvancedByNoteThreeWritten()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(10000));

        // asking does not change anything, so the same answer comes again
        rules.NeedsPreTelegram(OnlyF(0), UnitsPerDegree).Should().BeTrue();
        rules.NeedsPreTelegram(OnlyF(40000), UnitsPerDegree).Should().BeFalse();
        rules.NeedsPreTelegram(OnlyF(40000), UnitsPerDegree).Should().BeFalse();

        // after the write of 40000 a target of 30000 is lower
        WriteReal(rules, OnlyF(40000));
        rules.NeedsPreTelegram(OnlyF(30000), UnitsPerDegree).Should().BeTrue();
    }

    [Fact]
    public void PreTelegram_LowersTheReferenceButMovesNothing()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(50000));

        // pre-telegram of the target 40000 is 5 degrees lower
        var pre = MKControlPlusPositionRules.PreTarget(40000, UnitsPerDegree);
        pre.Should().Be(40000 - 8250);
        rules.NoteThreeWritten(OnlyF(pre), true, _ => UnitsPerDegree, 0.625f);

        // the real target is now clearly higher than the reference, and the pre-telegram started no move estimate
        rules.NeedsPreTelegram(OnlyF(40000), UnitsPerDegree).Should().BeFalse();
    }

    [Fact]
    public void NoteFourWritten_MakesTheReferenceUnknown_AndEndsTheRunningMove()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(10000));
        WriteReal(rules, OnlyF(60000));
        rules.IsMoveRunning.Should().BeTrue();

        rules.NoteFourWritten();

        rules.IsMoveRunning.Should().BeFalse();
        rules.NeedsPreTelegram(OnlyF(90000), UnitsPerDegree).Should().BeTrue();
    }

    [Fact]
    public void Reset_ForgetsEverything()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(60000));

        rules.Reset();

        rules.IsMoveRunning.Should().BeFalse();
        rules.ThreeGapRemaining().Should().Be(TimeSpan.Zero);
        rules.NeedsPreTelegram(OnlyF(90000), UnitsPerDegree).Should().BeTrue();
    }

    [Fact]
    public void MoveIsRunning_UntilTheEstimateExpires()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(0));

        // the first target of a channel counts as a long move, wait it out
        _time.Advance(MKControlPlusPositionRules.MaxFourDeferral);
        var distance = (int)(30 * UnitsPerDegree);
        WriteReal(rules, OnlyF(distance));
        var estimate = MKControlPlusPositionRules.EstimateMoveDuration(distance, UnitsPerDegree, 0.625f);

        _time.Advance(estimate - TimeSpan.FromMilliseconds(10));
        rules.IsMoveRunning.Should().BeTrue();

        _time.Advance(TimeSpan.FromMilliseconds(20));
        rules.IsMoveRunning.Should().BeFalse();
    }

    [Fact]
    public void FirstTargetOfAChannel_IsEstimatedWithTheLongestTime()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(0));

        _time.Advance(MKControlPlusPositionRules.MaxFourDeferral - TimeSpan.FromMilliseconds(10));
        rules.IsMoveRunning.Should().BeTrue();
    }

    [Fact]
    public void UnchangedTarget_StartsNoMove()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(0));
        _time.Advance(TimeSpan.FromSeconds(5));
        WriteReal(rules, OnlyF(0));

        rules.IsMoveRunning.Should().BeFalse();
    }

    [Fact]
    public void EstimateMoveDuration_GrowsWithDistanceAndIsLimited()
    {
        var shortMove = MKControlPlusPositionRules.EstimateMoveDuration((long)(10 * UnitsPerDegree), UnitsPerDegree, 0.625f);
        var longMove = MKControlPlusPositionRules.EstimateMoveDuration((long)(90 * UnitsPerDegree), UnitsPerDegree, 0.625f);
        var hugeMove = MKControlPlusPositionRules.EstimateMoveDuration((long)(3600 * UnitsPerDegree), UnitsPerDegree, 0.625f);
        var slowMove = MKControlPlusPositionRules.EstimateMoveDuration((long)(10 * UnitsPerDegree), UnitsPerDegree, 0.2f);

        // 300 ms + 10 degrees / 25 degrees per second
        shortMove.Should().BeCloseTo(TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(1));
        longMove.Should().BeGreaterThan(shortMove);
        hugeMove.Should().Be(MKControlPlusPositionRules.MaxFourDeferral);
        slowMove.Should().BeGreaterThan(shortMove);
        MKControlPlusPositionRules.EstimateMoveDuration(0, UnitsPerDegree, 0.625f).Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ThreeGap_IsTwoHundredMillisecondsAfterTheLastPositionMessage()
    {
        var rules = CreateRules();
        rules.ThreeGapRemaining().Should().Be(TimeSpan.Zero);

        WriteReal(rules, OnlyF(0));
        rules.ThreeGapRemaining().Should().Be(TimeSpan.FromMilliseconds(200));

        _time.Advance(TimeSpan.FromMilliseconds(150));
        rules.ThreeGapRemaining().Should().Be(TimeSpan.FromMilliseconds(50));

        _time.Advance(TimeSpan.FromMilliseconds(50));
        rules.ThreeGapRemaining().Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ThreeGap_IsFiveHundredMillisecondsAfterAPreTelegram_AndBackToTwoHundredAfterTheRealOne()
    {
        var rules = CreateRules();

        // the pre-telegram needs the long gap, which is not shortened by anything but time
        rules.NoteThreeWritten(OnlyF(1000), true, _ => UnitsPerDegree, 0.625f);
        rules.ThreeGapRemaining().Should().Be(MKControlPlusPositionRules.PreTelegramGap);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        rules.ThreeGapRemaining().Should().Be(TimeSpan.FromMilliseconds(250));
        _time.Advance(TimeSpan.FromMilliseconds(250));
        rules.ThreeGapRemaining().Should().Be(TimeSpan.Zero);

        // the real telegram that follows only needs the normal gap
        WriteReal(rules, OnlyF(2000));
        rules.ThreeGapRemaining().Should().Be(MKControlPlusPositionRules.MinThreeGap);
    }

    [Fact]
    public void SpeedMessage_IsDeferredWhileAMoveRuns_ButNotLongerThanThreeSeconds()
    {
        var rules = CreateRules();
        rules.ShouldDeferFour().Should().BeFalse("nothing runs yet");

        // a move of unknown distance is estimated with the longest time (3 s)
        WriteReal(rules, OnlyF(0));
        rules.ShouldDeferFour().Should().BeTrue();

        _time.Advance(TimeSpan.FromSeconds(2));
        rules.ShouldDeferFour().Should().BeTrue();

        // another move extends the running state, but the first deferral is only allowed to last 3 s
        WriteReal(rules, OnlyF((int)(80 * UnitsPerDegree)));
        _time.Advance(TimeSpan.FromMilliseconds(999));
        rules.ShouldDeferFour().Should().BeTrue();
        _time.Advance(TimeSpan.FromMilliseconds(2));
        rules.ShouldDeferFour().Should().BeFalse("the longest deferral is over");
    }

    [Fact]
    public void SpeedMessage_IsNotDeferredAfterTheMoveEstimateExpired()
    {
        var rules = CreateRules();
        WriteReal(rules, OnlyF(0));
        rules.ShouldDeferFour().Should().BeTrue();

        _time.Advance(TimeSpan.FromSeconds(3.1));

        rules.ShouldDeferFour().Should().BeFalse();
    }
}
