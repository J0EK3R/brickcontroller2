// Tests of the control source: inputs, the watchdog (leases, heartbeat), every stop trigger and the limits.
using System;
using System.Linq;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BrickController2.Tests.Mqtt;

// the control tests make devices apply outputs, which the static output observers see (for example the live value publisher of
// other tests): they run in the observer collection, one class after the other
[Collection("DeviceOutputObservers")]
public class MqttControlFeatureTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly RecordingDevice _motor = new("00:00:00:00:00:01");

    private ControlRig StartedRig(bool allow = true, bool listen = true, params RecordingDevice[] devices)
    {
        var rig = new ControlRig(allow, devices.Length == 0 ? [_motor] : devices);
        rig.Feature.Start();
        if (listen)
        {
            rig.Listen();
        }

        return rig;
    }

    // ---- off by default, subscriptions, device -------------------------------------------------------------------------

    [Fact]
    public void ControlSettings_AreOffByDefault()
    {
        new BrickController2.Mqtt.Settings.MqttControlSettings(new MemoryPreferences()).AllowControl.Should().BeFalse();
    }

    [Fact]
    public void StartAndStop_WithoutAMainThread_DoNotThrow_AndTheDeviceAppearsWithTheFirstListener()
    {
        using var rig = new ControlRig();
        rig.Dispatcher.Mode = DispatchMode.NoMainThread;

        var start = Record.Exception(rig.Feature.Start);
        rig.Dispatcher.Mode = DispatchMode.Inline;
        rig.Listen();

        start.Should().BeNull();
        rig.Gate.IsActive.Should().BeTrue();
        rig.Manager.GetInputDevices().Should().ContainSingle();

        rig.Dispatcher.Mode = DispatchMode.NoMainThread;
        rig.Feature.Invoking(f => f.Stop()).Should().NotThrow();
        rig.Gate.IsActive.Should().BeFalse();
    }

    [Fact]
    public void ADispatcherFailure_LeavesATrace_DebugForNoMainThread_WarningForAnythingElse()
    {
        using var rig = new ControlRig();
        rig.Dispatcher.Mode = DispatchMode.NoMainThread;
        rig.Feature.Start();
        rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Debug && l.Message.Contains("Unable to find main thread"));
        rig.Logs.Lines.Should().NotContain(l => l.Level == LogLevel.Warning);
        rig.Feature.Stop();

        using var other = new ControlRig();
        other.Dispatcher.Mode = DispatchMode.Faulty;
        other.Feature.Invoking(f => f.Start()).Should().NotThrow();
        other.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("could not attach the input device"));
    }

    [Fact]
    public void SwitchingAllowControlOff_StopsAcceptingMessages_EvenBeforeTheSessionRestarts()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.ControlSettings.AllowControl = false;
        rig.Receive("input/1/axis/y", "1");
        rig.Receive("cmd/stop_all", "1");

        rig.ValuesOf("x").Should().Equal(1f);
        rig.ValuesOf("y").Should().BeEmpty();
    }

    [Fact]
    public void AnInputWithoutAMainThread_DoesNotThrow_AndTheNextOneIsDeliveredWhenTheUiThreadExists()
    {
        using var rig = new ControlRig();
        rig.Feature.Start();
        rig.Listen();
        rig.Dispatcher.Mode = DispatchMode.NoMainThread;

        rig.Invoking(r => r.Receive("input/1/button/a", "1")).Should().NotThrow();
        rig.Dispatcher.Mode = DispatchMode.Inline;
        rig.Receive("input/1/button/b", "1");

        // the pump was not blocked by the failed post: the later input arrives (and drains the earlier one too)
        rig.ValuesOf("b").Should().Equal(1f);
    }

    [Fact]
    public void WhenControlIsOff_NothingIsSubscribed_NoDeviceExists_AndMessagesAreIgnored()
    {
        using var rig = StartedRig(allow: false);

        rig.Receive("input/1/axis/x", "1");
        rig.Receive("cmd/stop_all", "1");

        rig.Feature.Subscriptions.Should().BeEmpty();
        rig.Gate.IsActive.Should().BeFalse();
        rig.Manager.GetInputDevices().Should().BeEmpty();
        rig.Events.Should().BeEmpty();
        _motor.Writes.Should().BeEmpty("a stop command must not do anything while control is off");
    }

    [Fact]
    public void WhenControlIsOn_TheTwoFiltersAreSubscribed_WithTheirQos()
    {
        using var rig = StartedRig();

        rig.Feature.Subscriptions.Should().Equal(
            new MqttSubscription("bc2/test/input/1/#", 0),
            new MqttSubscription("bc2/test/cmd/+", 1));
    }

    [Fact]
    public void FeatureFlag_FollowsTheSetting_NotTheSession()
    {
        using var rig = new ControlRig(allowControl: false);

        rig.Feature.Name.Should().Be("control");
        rig.Feature.IsEnabled.Should().BeFalse();
        rig.ControlSettings.AllowControl = true;
        rig.Feature.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void Device_AppearsWhenTheFirstListenerSubscribes_AndGoesWhenTheLastLeaves()
    {
        using var rig = StartedRig(listen: false);
        rig.Manager.GetInputDevices().Should().BeEmpty("without a listener the manager creates no devices");

        rig.Listen();
        var device = rig.Manager.GetInputDevices().Should().ContainSingle().Subject;
        device.InputDeviceId.Should().Be("MQTT 1");
        device.InputDeviceNumber.Should().Be(1);
        device.Name.Should().Be("MQTT controller 1");

        rig.StopListening();
        rig.Manager.GetInputDevices().Should().BeEmpty();
    }

    [Fact]
    public void Device_IsAddedAtOnce_WhenControlIsSwitchedOnWhileSomeoneListens()
    {
        using var rig = new ControlRig(allowControl: true, _motor);
        rig.Listen();
        rig.Manager.GetInputDevices().Should().BeEmpty("control is not active yet");

        rig.Feature.Start();

        rig.Manager.GetInputDevices().Should().ContainSingle();
    }

    [Fact]
    public void Device_IsRemovedAtOnce_WhenControlEnds()
    {
        using var rig = StartedRig();

        rig.Feature.Stop();

        rig.Manager.GetInputDevices().Should().BeEmpty();
        rig.Gate.IsActive.Should().BeFalse();
    }

    // ---- inputs ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Axis_RaisesAnEventOfTheMqttController_AndOnlyWhenTheValueChanges()
    {
        using var rig = StartedRig();

        rig.Receive("input/1/axis/x", "0.5");
        rig.Receive("input/1/axis/x", "0.5");
        rig.Receive("input/1/axis/x", "0.75");
        rig.Receive("input/1/axis/x", "0");

        rig.Events.Should().Equal(
            ("MQTT 1", InputDeviceEventType.Axis, "x", 0.5f),
            ("MQTT 1", InputDeviceEventType.Axis, "x", 0.75f),
            ("MQTT 1", InputDeviceEventType.Axis, "x", 0f));
    }

    [Theory]
    [InlineData("1", 1f)]
    [InlineData("true", 1f)]
    [InlineData(" ON ", 1f)]
    [InlineData("pressed", 1f)]
    [InlineData("down", 1f)]
    [InlineData("0.9", 1f)]
    public void Button_PressedForms_RaiseExactlyOne(string payload, float expected)
    {
        using var rig = StartedRig();

        rig.Receive("input/1/button/a", payload);

        rig.Events.Should().Equal(("MQTT 1", InputDeviceEventType.Button, "a", expected));
    }

    [Fact]
    public void Button_TapOrderIsPreserved_ThroughTheQueue()
    {
        using var rig = StartedRig();
        rig.Dispatcher.Mode = DispatchMode.Queue;

        rig.Receive("input/1/button/a", "1");
        rig.Receive("input/1/button/a", "0");
        rig.Receive("input/1/button/a", "1");
        rig.Receive("input/1/button/a", "0");
        rig.Events.Should().BeEmpty("events are raised on the UI thread, not on the MQTT thread");
        rig.Dispatcher.RunQueued();

        rig.ValuesOf("a").Should().Equal(1f, 0f, 1f, 0f);
    }

    [Fact]
    public void Events_AreRaisedThroughTheDispatcher_InBatchesThatRepostThemselves()
    {
        using var rig = StartedRig();
        rig.Dispatcher.Mode = DispatchMode.Queue;

        for (var i = 0; i < 100; i++)
        {
            // every round over the 40 codes flips the sign, so every message is a change
            rig.Receive($"input/1/axis/a{i % 40}", i / 40 % 2 == 0 ? "0.5" : "-0.5");
            rig.Clock.Advance(TimeSpan.FromMilliseconds(5));
        }

        rig.Dispatcher.RunQueued();

        rig.Events.Count.Should().BeGreaterThan(64, "more than one batch of 64 samples was needed");
        rig.Dispatcher.Posted.Should().BeLessThan(10, "one drain is scheduled at a time, not one per message");
    }

    [Theory]
    [InlineData("input/1/axis/x", "abc")]
    [InlineData("input/1/axis/x", "1,5")]
    [InlineData("input/1/axis/x", "NaN")]
    [InlineData("input/1/axis/x", "Infinity")]
    [InlineData("input/1/axis/x", "1e999")]
    [InlineData("input/1/axis/x", "")]
    [InlineData("input/1/button/a", "maybe")]
    [InlineData("input/1/axis/../x", "1")]
    [InlineData("input/1/axis/#", "1")]
    [InlineData("input/1/axis/+", "1")]
    [InlineData("input/1/axis/", "1")]
    [InlineData("input/1/axis/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "1")]
    [InlineData("input/2/axis/x", "1")]
    [InlineData("input/1/joystick/x", "1")]
    [InlineData("input/1/axis/x/extra", "1")]
    [InlineData("cmd/unknown", "1")]
    [InlineData("other/topic", "1")]
    public void InvalidMessages_NeverRaiseAnEvent_NeverStopAnything_NeverThrow(string suffix, string payload)
    {
        using var rig = StartedRig();

        var exception = Record.Exception(() => rig.Receive(suffix, payload));

        exception.Should().BeNull();
        rig.Events.Should().BeEmpty();
        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void InvalidMessages_NeverRefreshALease()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        for (var i = 0; i < 6; i++)
        {
            rig.Advance(TimeSpan.FromMilliseconds(500));
            rig.Receive("input/1/axis/x", "garbage");
            rig.Receive("input/1/axis/x", "1", retain: true);
        }

        _motor.Last(0).Should().Be(0f, "the lease expired although garbage and retained messages kept arriving");
    }

    [Fact]
    public void RetainedMessages_AreIgnored_EvenWhenValid()
    {
        using var rig = StartedRig();

        rig.Receive("input/1/axis/x", "1", retain: true);
        rig.Receive("input/1/button/a", "1", retain: true);
        rig.Receive("cmd/stop_all", "1", retain: true);

        rig.Events.Should().BeEmpty();
        _motor.Writes.Should().BeEmpty("a retained stop_all must not stop anything either");
        rig.Feature.DroppedCount(MqttControlRejection.Retained).Should().Be(3);
    }

    [Fact]
    public void Axis_ValuesAreClampedAndSnapped_LikeAGamepad()
    {
        using var rig = StartedRig();

        rig.Receive("input/1/axis/x", "7");
        rig.Receive("input/1/axis/x", "0.03");
        rig.Receive("input/1/axis/y", "0.97");

        rig.ValuesOf("x").Should().Equal(1f, 0f);
        rig.ValuesOf("y").Should().Equal(1f);
    }

    [Fact]
    public void Device_IgnoresNewCodes_AfterTheCap()
    {
        using var rig = StartedRig();
        var device = (MqttInputDevice)rig.Manager.GetInputDevices().Single();

        for (var i = 0; i < MqttControlOptions.MaxCodes; i++)
        {
            device.Offer(InputDeviceEventType.Axis, $"c{i}", 0.5f).Should().BeTrue();
        }

        device.Offer(InputDeviceEventType.Axis, "one-too-many", 0.5f).Should().BeFalse();
        device.Offer(InputDeviceEventType.Axis, "c0", 0.25f).Should().BeTrue("a known code still works");
    }

    // ---- watchdog: leases ----------------------------------------------------------------------------------------------

    [Fact]
    public void HeldAxis_ThatIsNotRepeated_StopsEverythingAfterTheTimeout()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.Advance(TimeSpan.FromMilliseconds(2000));
        _motor.Writes.Should().BeEmpty("2000 ms are still within the lease");

        rig.Advance(TimeSpan.FromMilliseconds(250));

        _motor.Last(0).Should().Be(0f);
        _motor.Last(1).Should().Be(0f);
        rig.ValuesOf("x").Should().Equal(1f, 0f);
    }

    [Fact]
    public void HeldAxis_ThatIsRepeated_StaysAlive()
    {
        using var rig = StartedRig();

        for (var i = 0; i < 40; i++)
        {
            rig.Receive("input/1/axis/x", "0.8");
            rig.Advance(TimeSpan.FromMilliseconds(500));
        }

        _motor.Writes.Should().BeEmpty();
        rig.ValuesOf("x").Should().Equal(0.8f);
    }

    [Fact]
    public void HeldButton_ThatIsNotRepeated_StopsEverything()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/button/a", "1");

        rig.Advance(TimeSpan.FromMilliseconds(2250));

        _motor.Last(0).Should().Be(0f);
        rig.ValuesOf("a").Should().Equal(1f, 0f);
    }

    [Fact]
    public void Leases_AreTrackedPerKey_ADeadKeyIsNotKeptAliveByAHealthyOne()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/dead", "1");
        rig.Receive("input/1/axis/healthy", "1");

        for (var i = 0; i < 5; i++)
        {
            rig.Advance(TimeSpan.FromMilliseconds(500));
            rig.Receive("input/1/axis/healthy", "1");
        }

        _motor.Last(0).Should().Be(0f, "the dead axis expired although the other one kept talking");
        rig.ValuesOf("healthy").Should().Equal(1f, 0f); // the healthy axis is stopped too: a stop is a stop
    }

    [Fact]
    public void AfterAStop_AHeldKeyThatKeepsStreaming_StaysBlockedUntilItIsNeutral()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");
        rig.Advance(TimeSpan.FromMilliseconds(2250)); // watchdog stop
        rig.Events.Clear();

        rig.Receive("input/1/axis/x", "1");
        rig.Advance(TimeSpan.FromSeconds(30));
        rig.Receive("input/1/axis/x", "1");

        rig.Events.Should().BeEmpty("a blocked key is never unblocked by time");
        rig.Feature.DroppedCount(MqttControlRejection.Blocked).Should().Be(2);

        rig.Receive("input/1/axis/x", "0"); // neutral unblocks
        rig.Receive("input/1/axis/x", "0.5");

        rig.ValuesOf("x").Should().Equal(0.5f);
    }

    [Fact]
    public void BlockedMessages_DoNotRefreshAnything()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");
        rig.Advance(TimeSpan.FromMilliseconds(2250));
        _motor.Writes.Should().NotBeEmpty();
        var writesAfterStop = _motor.Writes.Length;

        for (var i = 0; i < 20; i++)
        {
            rig.Receive("input/1/axis/x", "1");
            rig.Advance(TimeSpan.FromMilliseconds(500));
        }

        _motor.Writes.Length.Should().Be(writesAfterStop, "nothing is held, so the watchdog has nothing to stop again");
    }

    [Fact]
    public void ANeutralMessage_EndsTheLease()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");
        rig.Receive("input/1/axis/x", "0");

        rig.Advance(TimeSpan.FromSeconds(10));

        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void TooManyHeldKeys_AreIgnored()
    {
        using var rig = StartedRig();
        for (var i = 0; i < MqttControlOptions.MaxLeases + 5; i++)
        {
            rig.Receive($"input/1/axis/k{i}", "0.5");
            rig.Clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        rig.Events.Count.Should().Be(MqttControlOptions.MaxLeases);
        rig.Feature.DroppedCount(MqttControlRejection.TooManyKeys).Should().Be(5);
    }

    // ---- watchdog: heartbeat -------------------------------------------------------------------------------------------

    [Fact]
    public void Heartbeat_WhenItGoesSilent_StopsEverything_EvenWithoutHeldInputs()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/button/toggle", "1"); // a latched action: pressed and released, no lease remains
        rig.Receive("input/1/button/toggle", "0");
        rig.Receive("input/1/alive", "1");
        _motor.Writes.Should().BeEmpty();

        rig.Advance(TimeSpan.FromMilliseconds(2000));
        _motor.Writes.Should().BeEmpty();
        rig.Advance(TimeSpan.FromMilliseconds(250));

        _motor.Last(0).Should().Be(0f);
        rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("heartbeat"));
    }

    [Fact]
    public void Heartbeat_WhenItKeepsBeating_NothingStops()
    {
        using var rig = StartedRig();

        for (var i = 0; i < 30; i++)
        {
            rig.Receive("input/1/alive", "1");
            rig.Advance(TimeSpan.FromMilliseconds(500));
        }

        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void Heartbeat_AFarewell_DisarmsIt()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/alive", "1");
        rig.Receive("input/1/alive", "off");

        rig.Advance(TimeSpan.FromSeconds(10));

        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void WithoutAHeartbeat_NoSessionLeaseExists()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/button/toggle", "1");
        rig.Receive("input/1/button/toggle", "0");

        rig.Advance(TimeSpan.FromSeconds(60));

        _motor.Writes.Should().BeEmpty("a publisher that never sends alive keeps the plain per-key behaviour");
    }

    // ---- stop triggers -------------------------------------------------------------------------------------------------

    [Fact]
    public void ConnectionLoss_StopsEverything_WhenMqttMovedSomething()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.Feature.OnConnectionLost();

        _motor.Last(0).Should().Be(0f);
        rig.ValuesOf("x").Should().Equal(1f, 0f);
    }

    [Fact]
    public void ConnectionLoss_DoesNotTouchTheDevices_WhenMqttNeverMovedAnything()
    {
        using var rig = StartedRig();

        rig.Feature.OnConnectionLost();
        rig.Feature.OnConnectionLost();

        _motor.Writes.Should().BeEmpty("a gamepad may be driving the models while the broker flaps");
    }

    [Fact]
    public void ConnectionLoss_BlocksTheHeldKeys_AfterTheReconnect()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");
        rig.Feature.OnConnectionLost();
        rig.Events.Clear();

        rig.Receive("input/1/axis/x", "1");

        rig.Events.Should().BeEmpty();
    }

    [Fact]
    public void SessionEnd_StopsEverything_AndRemovesTheDevice()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.Feature.Stop();

        _motor.Last(0).Should().Be(0f);
        rig.ValuesOf("x").Should().Equal(1f, 0f);
        rig.Manager.GetInputDevices().Should().BeEmpty();
    }

    [Fact]
    public void SwitchingControlOff_AndRestarting_LeavesNothingActive()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.Feature.Stop();
        rig.ControlSettings.AllowControl = false;
        rig.Feature.Start();
        rig.Receive("input/1/axis/x", "1");

        rig.Feature.Subscriptions.Should().BeEmpty();
        rig.Manager.GetInputDevices().Should().BeEmpty();
        rig.ValuesOf("x").Should().Equal(1f, 0f); // the second press never arrived
    }

    [Fact]
    public void ApplicationSleep_StopsEverything_WhenMqttMovedSomething()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.Background.Sleep();

        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public void ApplicationSleep_DoesNothing_WhenMqttMovedNothing()
    {
        using var rig = StartedRig();

        rig.Background.Sleep();

        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void ApplicationSleep_IsNotObservedAfterTheSessionEnded()
    {
        using var rig = StartedRig();
        rig.Feature.Stop();
        _motor.Writes.Should().BeEmpty();

        rig.Background.Sleep();

        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public void StopAllCommand_AlwaysRuns_AndBlocksTheHeldKeys()
    {
        using var rig = StartedRig();

        rig.Receive("cmd/stop_all", string.Empty);

        _motor.Last(0).Should().Be(0f);
        _motor.Last(1).Should().Be(0f);

        rig.Receive("input/1/axis/x", "1");
        rig.Receive("cmd/stop_all", "go");
        rig.Receive("input/1/axis/x", "1");

        rig.ValuesOf("x").Should().Equal(1f, 0f);
    }

    [Fact]
    public void StopAllCommand_IsRateLimited()
    {
        using var rig = StartedRig();

        for (var i = 0; i < 20; i++)
        {
            rig.Receive("cmd/stop_all", "1");
        }

        rig.Feature.DroppedCount(MqttControlRejection.RateLimited).Should().Be(15);
        rig.Clock.Advance(Second);
        rig.Receive("cmd/stop_all", "1");
        rig.Feature.DroppedCount(MqttControlRejection.RateLimited).Should().Be(15, "the bucket refilled");
    }

    [Fact]
    public void AStopAllThatIsRateLimited_IsPostponed_NotLost()
    {
        using var rig = StartedRig();
        for (var i = 0; i < 5; i++)
        {
            rig.Receive("cmd/stop_all", "1");
        }

        // the bucket is empty: the next request is refused now, but one stop must still follow it
        rig.Receive("input/1/axis/x", "1");
        rig.Receive("cmd/stop_all", "1");
        rig.Feature.DroppedCount(MqttControlRejection.RateLimited).Should().Be(1);
        rig.ValuesOf("x").Should().Equal(1f);

        rig.Advance(TimeSpan.FromSeconds(1));

        rig.ValuesOf("x").Should().Equal(1f, 0f); // the postponed stop released the held input
        _motor.Last(0).Should().Be(0f);
    }

    [Fact]
    public void ManyRateLimitedStopAlls_GiveExactlyOnePostponedStop()
    {
        using var rig = StartedRig();
        for (var i = 0; i < 5; i++)
        {
            rig.Receive("cmd/stop_all", "1");
        }

        rig.Receive("input/1/axis/x", "1");
        for (var i = 0; i < 50; i++)
        {
            rig.Receive("cmd/stop_all", "1");
        }

        rig.Advance(TimeSpan.FromSeconds(3));

        rig.ValuesOf("x").Should().Equal(1f, 0f);
        // the held input is blocked until it is neutral again; after that it works and no second stop is pending
        rig.Receive("input/1/axis/x", "0");
        rig.Receive("input/1/axis/x", "0.5");
        rig.Advance(TimeSpan.FromSeconds(1));
        rig.ValuesOf("x").Last().Should().Be(0.5f);
    }

    [Fact]
    public void AnAcceptedStopAll_CancelsThePostponedStopOfAnEarlierRefusedOne()
    {
        using var rig = StartedRig();
        for (var i = 0; i < 5; i++)
        {
            rig.Receive("cmd/stop_all", "1");
        }

        rig.Receive("cmd/stop_all", "1"); // refused: a stop is postponed
        rig.Feature.DroppedCount(MqttControlRejection.RateLimited).Should().Be(1);

        // one token is back (200 ms) but the watchdog (250 ms) has not ticked yet: the next request is accepted and stops
        rig.Advance(TimeSpan.FromMilliseconds(210));
        rig.Receive("cmd/stop_all", "1");

        // the output is restarted after that stop
        rig.Receive("input/1/axis/x", "0");
        rig.Receive("input/1/axis/x", "1");
        var before = rig.ValuesOf("x").Length;

        // the watchdog ticks at 250 ms (no token yet) and at 500 ms (a token is back: the unfixed code stopped a second time)
        rig.Advance(TimeSpan.FromMilliseconds(300));

        rig.ValuesOf("x").Length.Should().Be(before, "the accepted request already served the postponed one");
        rig.ValuesOf("x").Last().Should().Be(1f);
    }

    [Fact]
    public void ARefusedStopAllAfterAnAcceptedOne_StillGetsItsOwnPostponedStop()
    {
        using var rig = StartedRig();
        for (var i = 0; i < 4; i++)
        {
            rig.Receive("cmd/stop_all", "1");
        }

        rig.Receive("input/1/axis/x", "0");
        rig.Receive("cmd/stop_all", "1"); // accepted (the last token)
        rig.Receive("input/1/axis/x", "1");
        rig.Receive("cmd/stop_all", "1"); // refused after the accepted one
        rig.ValuesOf("x").Last().Should().Be(1f);

        rig.Advance(TimeSpan.FromMilliseconds(300));

        rig.ValuesOf("x").Last().Should().Be(0f, "the late request got its postponed stop");
        var after = rig.ValuesOf("x").Length;
        rig.Advance(TimeSpan.FromSeconds(2));
        rig.ValuesOf("x").Length.Should().Be(after, "exactly one postponed stop");
    }

    [Fact]
    public void APostponedStopAll_IsNotLost_WhenTheSessionEndsBeforeTheWatchdogRuns()
    {
        using var rig = StartedRig();
        for (var i = 0; i < 6; i++)
        {
            rig.Receive("cmd/stop_all", "1"); // the sixth is refused
        }

        var writes = _motor.Writes.Length;
        rig.Feature.Stop(); // a conditional stop: nothing was driven by MQTT, but a request is waiting

        _motor.Writes.Length.Should().BeGreaterThan(writes, "the waiting request made the stop at the session end unconditional");
    }

    [Fact]
    public void RefreshCommand_RequestsASnapshot_AtMostOnceEveryTwoSeconds()
    {
        using var rig = StartedRig();

        rig.Receive("cmd/refresh", "1");
        rig.Receive("cmd/refresh", "1");
        rig.Session.Snapshots.Should().Be(1);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(2100));
        rig.Receive("cmd/refresh", "1");

        rig.Session.Snapshots.Should().Be(2);
    }

    [Fact]
    public void DeviceRemoval_BlocksTheHeldKeys_ForTheNextListener()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.StopListening(); // the Play page closes while the publisher keeps streaming
        rig.Listen();        // a new Play page opens
        rig.Events.Clear();
        rig.Receive("input/1/axis/x", "1");

        rig.Events.Should().BeEmpty("a held key must not start a motor when a page opens");
        rig.Receive("input/1/axis/x", "0");
        rig.Receive("input/1/axis/x", "0.5");
        rig.ValuesOf("x").Should().Equal(0.5f);
    }

    // ---- limits ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Flood_IsBoundedByTheRateLimit()
    {
        using var rig = StartedRig();

        for (var i = 0; i < 1000; i++)
        {
            rig.Receive($"input/1/axis/a{i % 50}", i % 2 == 0 ? "0.5" : "-0.5");
        }

        rig.Events.Count.Should().BeLessThanOrEqualTo(MqttControlOptions.MessagesPerSecond);
        rig.Feature.DroppedCount(MqttControlRejection.RateLimited).Should().BeGreaterThanOrEqualTo(800);
    }

    [Fact]
    public void QueueOverflow_StopsEverything_EvenWhenTheUiThreadNeverRuns()
    {
        using var rig = StartedRig();
        rig.Dispatcher.Mode = DispatchMode.Blocked;

        for (var i = 0; i < MqttControlOptions.QueueCapacity + 20; i++)
        {
            rig.Receive($"input/1/axis/a{i % 30}", i % 2 == 0 ? "0.5" : "-0.5");
            rig.Clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        _motor.Last(0).Should().Be(0f, "the devices are zeroed directly, without the UI thread");
        rig.Logs.Lines.Should().Contain(l => l.Message.Contains("overflow"));
    }

    [Fact]
    public void Stop_ZeroesTheDevicesDirectly_EvenWhenTheUiThreadIsBlocked()
    {
        using var rig = StartedRig();
        rig.Dispatcher.Mode = DispatchMode.Blocked;
        rig.Receive("input/1/axis/x", "1");

        rig.Receive("cmd/stop_all", "1");

        _motor.Last(0).Should().Be(0f);
        _motor.Last(1).Should().Be(0f);
    }

    [Fact]
    public void Stop_ReleasesTheInputsOnTheUiThread_NotOnTheCallingThread()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");
        rig.Dispatcher.Mode = DispatchMode.Queue;

        rig.Receive("cmd/stop_all", "1");
        _motor.Last(0).Should().Be(0f);
        rig.ValuesOf("x").Should().Equal(1f);

        rig.Dispatcher.RunQueued();

        rig.ValuesOf("x").Should().Equal(1f, 0f);
    }

    [Fact]
    public void Stop_DropsSamplesThatWereStillQueued()
    {
        using var rig = StartedRig();
        rig.Dispatcher.Mode = DispatchMode.Queue;
        rig.Receive("input/1/button/a", "1");

        rig.Receive("cmd/stop_all", "1");
        rig.Dispatcher.RunQueued();

        rig.ValuesOf("a").Should().BeEmpty("the press was queued but never delivered: the stop discarded it");
    }

    // ---- logging --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Stop_IsLoggedAsAWarning_InTheControlCategory_WithTheReason()
    {
        using var rig = StartedRig();
        rig.Receive("input/1/axis/x", "1");

        rig.Advance(TimeSpan.FromMilliseconds(2250));

        rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning
            && l.Category == MqttControlOptions.LogCategory
            && l.Message.Contains("axis/x"));
    }

    [Fact]
    public void LogCategory_IsNotExcludedFromTheMqttLogPipeline()
    {
        // the pipeline drops categories that start with this prefix (loop guard): the stop reasons must pass
        MqttControlOptions.LogCategory.Should().NotStartWith("BrickController2.Mqtt");
    }

    [Fact]
    public void PayloadsOfStrangers_AreNeverLogged()
    {
        using var rig = StartedRig();

        rig.Receive("input/1/axis/x", "SECRET-PAYLOAD");
        rig.Receive("input/1/axis/SECRET-CODE-WITH-A-VERY-LONG-NAME-THAT-IS-INVALID", "1");
        rig.Advance(TimeSpan.FromSeconds(3));

        rig.Logs.Lines.Should().NotContain(l => l.Message.Contains("SECRET"));
        rig.Logs.Lines.Should().Contain(l => l.Message.Contains("InvalidValue"), "a summary of the reasons is logged");
    }

    [Fact]
    public void RefusedSubscription_IsLoggedOnce_AndTheSessionContinues()
    {
        using var rig = StartedRig();
        var input = rig.Feature.Subscriptions[0];

        rig.Feature.OnSubscribeResult(input, granted: false);
        rig.Feature.OnSubscribeResult(input, granted: false);

        rig.Logs.Lines.Count(l => l.Message.Contains("refused")).Should().Be(1);
        rig.Receive("input/1/axis/x", "1");
        rig.ValuesOf("x").Should().Equal(1f);
    }

    [Fact]
    public void AnonymousLogin_WarnsAtEveryConnect()
    {
        using var rig = StartedRig();
        rig.Settings.User = string.Empty;
        var input = rig.Feature.Subscriptions[0];

        rig.Feature.OnSubscribeResult(input, granted: true);
        rig.Feature.OnSubscribeResult(input, granted: true);

        rig.Logs.Lines.Count(l => l.Level == LogLevel.Warning && l.Message.Contains("anonymous")).Should().Be(2);
    }

    [Fact]
    public void AuthenticatedTlsConnection_DoesNotWarn()
    {
        using var rig = StartedRig();

        rig.Feature.OnSubscribeResult(rig.Feature.Subscriptions[0], granted: true);

        rig.Logs.Lines.Should().BeEmpty();
    }

    [Fact]
    public void ConnectionWithoutTlsToARemoteBroker_Warns_ButLocalhostDoesNot()
    {
        using var rig = StartedRig();
        rig.Settings.Tls = BrickController2.Mqtt.Settings.MqttTlsMode.Off;
        var input = rig.Feature.Subscriptions[0];

        rig.Feature.OnSubscribeResult(input, granted: true);
        rig.Logs.Lines.Should().ContainSingle(l => l.Message.Contains("not encrypted"));

        rig.Settings.Broker = "localhost";
        rig.Feature.OnSubscribeResult(input, granted: true);
        rig.Logs.Lines.Count(l => l.Message.Contains("not encrypted")).Should().Be(1);
    }
}
