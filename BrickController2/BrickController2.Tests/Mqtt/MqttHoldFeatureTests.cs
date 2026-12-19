// The hold input forms in the control source: hold without heartbeat, expiry as a normal end, every stop trigger, limits.
using System;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BrickController2.Tests.Mqtt;

// the control tests make devices apply outputs, which the static output observers see: one class after the other
[Collection("DeviceOutputObservers")]
public class MqttHoldFeatureTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly RecordingDevice _motor = new("00:00:00:00:00:01");

    private ControlRig StartedRig()
    {
        var rig = new ControlRig(true, _motor);
        rig.Feature.Start();
        rig.Listen();
        return rig;
    }

    private static string Hold(double value, double seconds)
        => FormattableString.Invariant($"{{\"value\":{value},\"seconds\":{seconds}}}");

    [Fact]
    public void AxisHold_RaisesTheValue_ThenNeutralAtTheDeadline_WithoutAnyRepetition()
    {
        using var rig = StartedRig();

        rig.Receive("input/1/axis/x/hold", Hold(0.8, 5));
        rig.Advance(4 * Second);
        rig.ValuesOf("x").Should().Equal(0.8f);

        rig.Advance(Second + TimeSpan.FromMilliseconds(250));

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
        rig.Logs.Lines.Should().NotContain(l => l.Level == LogLevel.Warning, "an expiring hold is a normal end");
    }

    [Fact]
    public void AHold_SurvivesLongerThanTwoSeconds_WhileAPlainLeaseIsStoppedAfterTwo()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(1, 8));
        rig.Receive("input/1/axis/y", "1");

        rig.Advance(TimeSpan.FromMilliseconds(2250));

        rig.ValuesOf("y").Should().Equal(1f, 0f); // the plain lease was not repeated
        rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("axis/y"));
        // the stop blocks every held input, the hold too (they all stop together, like any stop)
        rig.ValuesOf("x").Should().Equal(1f, 0f);
    }

    [Fact]
    public void AHoldAlone_IsNotStoppedByTheLeaseTimeout()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.5, 10));

        rig.Advance(6 * Second);

        rig.ValuesOf("x").Should().Equal(0.5f);
        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void ButtonTap_IsReleasedAfterAboutTheRequestedTime()
    {
        using var rig = StartedRig();

        rig.Receive("input/1/button/a/hold", "{\"seconds\":0.2}");
        rig.ValuesOf("a").Should().Equal(1f);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(150));
        rig.ValuesOf("a").Should().Equal(1f);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(100));

        rig.ValuesOf("a").Should().Equal(1f, 0f);
    }

    [Fact]
    public void ANewHold_ReplacesTheOldOne_NewDeadline()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.5, 5));
        rig.Advance(3 * Second);

        rig.Receive("input/1/axis/x/hold", Hold(-0.5, 5));
        rig.Advance(3 * Second);
        rig.ValuesOf("x").Should().Equal(0.5f, -0.5f);

        rig.Advance(2 * Second + TimeSpan.FromMilliseconds(250));
        rig.ValuesOf("x").Should().Equal(0.5f, -0.5f, 0f);
    }

    [Fact]
    public void ANeutralValue_EndsTheHoldAtOnce_AndNoLaterNeutralIsRaised()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 5));

        rig.Receive("input/1/axis/x/hold", Hold(0, 5));
        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
        rig.Advance(6 * Second);

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
    }

    [Fact]
    public void ThePlainFormNeutral_AlsoEndsAHold()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 5));

        rig.Receive("input/1/axis/x", "0");

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
    }

    [Fact]
    public void ASecondsValueOverTheSetting_IsClamped_NotRejected()
    {
        using var rig = StartedRig();
        rig.ControlSettings.MaxHoldSeconds.Should().Be(10);

        rig.Receive("input/1/axis/x/hold", Hold(0.5, 3600));
        rig.Advance(9 * Second);
        rig.ValuesOf("x").Should().Equal(0.5f);
        rig.Advance(Second + TimeSpan.FromMilliseconds(250));

        rig.ValuesOf("x").Should().Equal(0.5f, 0f);
        rig.Feature.DroppedCount(MqttControlRejection.InvalidValue).Should().Be(0);
    }

    [Fact]
    public void TheMaxHoldSetting_IsUsedForTheClamp()
    {
        using var rig = StartedRig();
        rig.ControlSettings.MaxHoldSeconds = 5;

        rig.Receive("input/1/axis/x/hold", Hold(0.5, 30));
        rig.Advance(5 * Second + TimeSpan.FromMilliseconds(250));

        rig.ValuesOf("x").Should().Equal(0.5f, 0f);
    }

    [Fact]
    public void InvalidHoldMessages_AreDropped_AndNeverRefreshAnything()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.5, 5));

        rig.Receive("input/1/axis/x/hold", "not json");
        rig.Receive("input/1/axis/x/hold", "{\"value\":0.5}");
        rig.Receive("input/1/axis/x/hold", "{\"value\":0.5,\"seconds\":-1}");
        rig.Advance(5 * Second + TimeSpan.FromMilliseconds(250));

        rig.Feature.DroppedCount(MqttControlRejection.InvalidValue).Should().Be(3);
        rig.ValuesOf("x").Should().Equal(0.5f, 0f); // the dropped messages did not extend the hold
    }

    [Fact]
    public void ARetainedHold_IsIgnored()
    {
        using var rig = StartedRig();

        rig.Receive("input/1/axis/x/hold", Hold(1, 5), retain: true);

        rig.Events.Should().BeEmpty();
        rig.Feature.DroppedCount(MqttControlRejection.Retained).Should().Be(1);
    }

    [Fact]
    public void TwoKeys_OneExpiring_DoesNotStopTheOther()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.5, 1));
        rig.Receive("input/1/axis/y/hold", Hold(0.5, 8));

        rig.Advance(2 * Second);

        rig.ValuesOf("x").Should().Equal(0.5f, 0f);
        rig.ValuesOf("y").Should().Equal(0.5f);
        _motor.Writes.Should().BeEmpty("an expiring hold is not a stop");
        rig.Advance(7 * Second);
        rig.ValuesOf("y").Should().Equal(0.5f, 0f);
    }

    [Fact]
    public void StopAllCommand_EndsHolds_AndBlocksTheKeyUntilNeutral()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Receive("cmd/stop_all", "1");

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
        _motor.Last(0).Should().Be(0f);
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));
        rig.Feature.DroppedCount(MqttControlRejection.Blocked).Should().Be(1);
        rig.Receive("input/1/axis/x/hold", Hold(0, 8));
        rig.Receive("input/1/axis/x/hold", Hold(0.4, 8));
        rig.ValuesOf("x").Should().Equal(0.8f, 0f, 0.4f);
    }

    [Fact]
    public void ConnectionLoss_EndsHolds_AndBlocksTheKey()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Feature.OnConnectionLost();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
        rig.Feature.DroppedCount(MqttControlRejection.Blocked).Should().Be(1);
        rig.Advance(9 * Second);
        rig.ValuesOf("x").Should().Equal(0.8f, 0f); // a hold that was ended by a stop does not expire a second time
    }

    [Fact]
    public void ControlOff_EndsHolds()
    {
        var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Feature.Stop();
        rig.Advance(9 * Second);

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
        rig.Dispose();
    }

    [Fact]
    public void ABackgroundEvent_EndsHolds()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Background.Sleep();

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
    }

    [Fact]
    public void ASilentArmedHeartbeat_StopsHolds_Too()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/alive", "1");
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Advance(TimeSpan.FromMilliseconds(2250));

        rig.ValuesOf("x").Should().Equal(0.8f, 0f);
        rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("heartbeat"));
    }

    [Fact]
    public void AHold_CountsAsMqttActivity_ForAConditionalStop()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Feature.OnConnectionLost();

        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public void WithControlOff_HoldMessagesAreIgnored()
    {
        using var rig = new ControlRig(false, _motor);
        rig.Feature.Start();
        rig.Listen();

        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Events.Should().BeEmpty();
    }

    [Fact]
    public void TheSettingAllowControlOffInBetween_IsTheSecondBarrier_ForHolds()
    {
        using var rig = StartedRig();
        rig.ControlSettings.AllowControl = false;

        rig.Receive("input/1/axis/x/hold", Hold(0.8, 8));

        rig.Events.Should().BeEmpty();
    }

    [Fact]
    public void HoldsAndPlainMessagesShareTheRateLimit()
    {
        using var rig = StartedRig();

        for (var i = 0; i < MqttControlOptions.MessagesPerSecond + 20; i++)
        {
            rig.Receive("input/1/axis/x/hold", Hold(i % 2 == 0 ? 0.5 : 0.25, 5));
        }

        rig.Feature.DroppedCount(MqttControlRejection.RateLimited).Should().BeGreaterThanOrEqualTo(20);
    }

    [Fact]
    public void TheMaxHoldSetting_DefaultsToTen_AndIgnoresValuesThatAreNoChoice()
    {
        var preferences = new MemoryPreferences();
        var settings = new BrickController2.Mqtt.Settings.MqttControlSettings(preferences);
        settings.MaxHoldSeconds.Should().Be(10);

        settings.MaxHoldSeconds = 60;
        settings.MaxHoldSeconds.Should().Be(60);

        preferences.Set("MaxHoldSeconds", 7, "Mqtt");
        settings.MaxHoldSeconds.Should().Be(10);
    }
}
