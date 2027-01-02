// Unit tests of DeviceRelease (zero all outputs, bounded hold for advertising devices, disconnect) and OutputActivity.
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.UI.Helpers;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.UI.Helpers;

public class DeviceReleaseTests
{
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(500);

    private static (FakeAdvertisingDevice Device, FakeBehavior Behavior) Advertising(int channels = 4)
    {
        var b = new FakeBehavior { Channels = channels };
        var d = new FakeAdvertisingDevice(b);
        d.SetState(DeviceState.Connected);
        return (d, b);
    }

    private static (FakeGattDevice Device, FakeBehavior Behavior) Gatt(int channels = 4)
    {
        var b = new FakeBehavior { Channels = channels };
        var d = new FakeGattDevice(b);
        d.SetState(DeviceState.Connected);
        return (d, b);
    }

    [Fact]
    public async Task AllChannelsAreZeroedBeforeTheDisconnect()
    {
        var (device, b) = Advertising(3);
        var clock = new FakeClock();

        var release = DeviceRelease.ZeroAndDisconnectAsync(device, Hold, clock);
        await clock.WaitForTimerAsync();
        clock.Advance(Hold);
        await release;

        b.Log.Entries.Should().Equal("set 0 0", "set 1 0", "set 2 0", "disconnect");
    }

    [Fact]
    public async Task AdvertisingDevice_StaysConnectedUntilTheHoldElapsed()
    {
        var (device, b) = Advertising();
        var clock = new FakeClock();

        var release = DeviceRelease.ZeroAndDisconnectAsync(device, Hold, clock);
        await clock.WaitForTimerAsync();

        clock.Advance(TimeSpan.FromMilliseconds(499));
        await Task.Delay(50);
        b.Log.Entries.Should().NotContain("disconnect");
        release.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await release;
        b.Log.Entries.Count(e => e == "disconnect").Should().Be(1);
    }

    [Fact]
    public async Task Hold_IsCappedAtMaxHold()
    {
        var (device, b) = Advertising();
        var clock = new FakeClock();

        var release = DeviceRelease.ZeroAndDisconnectAsync(device, TimeSpan.FromSeconds(30), clock);
        await clock.WaitForTimerAsync();
        clock.Advance(DeviceRelease.MaxHold);
        await release;

        b.Log.Entries.Should().Contain("disconnect");
    }

    [Fact]
    public async Task IdleAdvertisingDevice_IsDisconnectedWithoutWaiting()
    {
        var (device, b) = Advertising(2);
        var clock = new FakeClock();

        // the clock is never advanced: a hold would hang
        await DeviceRelease.ZeroAndDisconnectAsync(device, TimeSpan.Zero, clock).WaitAsync(TimeSpan.FromSeconds(5));

        b.Log.Entries.Should().Equal("set 0 0", "set 1 0", "disconnect");
        clock.PendingTimers.Should().Be(0);
    }

    [Fact]
    public async Task GattDevice_IsZeroedAndDisconnectedWithoutHold()
    {
        var (device, b) = Gatt(2);
        var clock = new FakeClock();

        await DeviceRelease.ZeroAndDisconnectAsync(device, Hold, clock).WaitAsync(TimeSpan.FromSeconds(5));

        b.Log.Entries.Should().Equal("set 0 0", "set 1 0", "disconnect");
    }

    [Fact]
    public async Task DeviceThatIsNotConnected_IsNotZeroedButStillDisconnected()
    {
        var b = new FakeBehavior();
        var device = new FakeAdvertisingDevice(b); // Disconnected
        var clock = new FakeClock();

        await DeviceRelease.ZeroAndDisconnectAsync(device, Hold, clock).WaitAsync(TimeSpan.FromSeconds(5));

        b.Log.Entries.Should().Equal("disconnect");
    }

    [Fact]
    public async Task FailingChannel_DoesNotStopTheOtherChannelsOrTheDisconnect()
    {
        var (device, b) = Gatt(3);
        b.ThrowOnChannel = 1;

        await DeviceRelease.ZeroAndDisconnectAsync(device, TimeSpan.Zero, new FakeClock()).WaitAsync(TimeSpan.FromSeconds(5));

        b.Log.Entries.Should().Equal("set 0 0", "set 1 0", "set 2 0", "disconnect");
    }

    [Fact]
    public async Task SeveralDevices_ShareOneHoldAndAreAllDisconnected()
    {
        var (first, b1) = Advertising(1);
        var (second, b2) = Advertising(1);
        var clock = new FakeClock();

        var release = DeviceRelease.ZeroAndDisconnectAsync([first, second], Hold, clock);
        await clock.WaitForTimerAsync();
        clock.PendingTimers.Should().Be(1); // one hold for both, not one each
        clock.Advance(Hold);
        await release;

        b1.Log.Entries.Should().Equal("set 0 0", "disconnect");
        b2.Log.Entries.Should().Equal("set 0 0", "disconnect");
    }

    [Fact]
    public async Task ReleaseReturnsAPendingTaskWhileHolding_NothingBlocksTheCaller()
    {
        var (device, _) = Advertising();
        var clock = new FakeClock();

        var release = DeviceRelease.ZeroAndDisconnectAsync(device, Hold, clock);
        await clock.WaitForTimerAsync();

        release.IsCompleted.Should().BeFalse();
        clock.Advance(Hold);
        await release;
    }

    [Fact]
    public async Task WaitPendingRelease_CompletesOnlyAfterTheDisconnectFinished()
    {
        var (device, b) = Advertising();
        var clock = new FakeClock();

        var release = DeviceRelease.ZeroAndDisconnectAsync(device, Hold, clock);
        await clock.WaitForTimerAsync();

        var wait = DeviceRelease.WaitPendingReleaseAsync(device);
        wait.IsCompleted.Should().BeFalse();
        device.DeviceState.Should().Be(DeviceState.Connected);

        clock.Advance(Hold);
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        device.DeviceState.Should().Be(DeviceState.Disconnected);
        await release;
    }

    [Fact]
    public async Task WaitPendingRelease_WithoutRelease_ReturnsAtOnce()
    {
        var (device, _) = Advertising();

        await DeviceRelease.WaitPendingReleaseAsync(device).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void OutputActivity_NeverDriven_NeedsNoHold()
    {
        new OutputActivity(new FakeClock()).RemainingHold().Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void OutputActivity_HeldValue_NeedsTheFullHoldHoweverLongAgo()
    {
        var clock = new FakeClock();
        var activity = new OutputActivity(clock);

        activity.Note(0, 0.8f);
        clock.Advance(TimeSpan.FromSeconds(10));

        activity.RemainingHold().Should().Be(DeviceRelease.ZeroHold);
    }

    [Fact]
    public void OutputActivity_AfterTheReleaseToZero_OnlyTheRemainderIsNeeded()
    {
        var clock = new FakeClock();
        var activity = new OutputActivity(clock);

        activity.Note(0, 0.8f);
        clock.Advance(TimeSpan.FromSeconds(1));
        activity.Note(0, 0f);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        activity.RemainingHold().Should().Be(TimeSpan.FromMilliseconds(300));

        clock.Advance(TimeSpan.FromMilliseconds(300));
        activity.RemainingHold().Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void OutputActivity_RewritingTheSameValue_IsNoChange()
    {
        var clock = new FakeClock();
        var activity = new OutputActivity(clock);

        activity.Note(0, 0f);

        activity.RemainingHold().Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void OutputActivity_MarkDriven_HoldsUntilReset()
    {
        var clock = new FakeClock();
        var activity = new OutputActivity(clock);

        activity.MarkDriven();
        clock.Advance(TimeSpan.FromMinutes(1));
        activity.RemainingHold().Should().Be(DeviceRelease.ZeroHold);

        activity.Reset();
        activity.RemainingHold().Should().Be(TimeSpan.Zero);
    }
}
