using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Lease table, expiry timer, raw holds and rate limits on a fake clock.
/// </summary>
public class ControlLeaseTests : IDisposable
{
    private readonly ControlHarness _h = new();
    private readonly ControlTestDevice _device;

    public ControlLeaseTests()
    {
        _device = _h.AddDevice("AA", 4, DeviceState.Connected);
        // These tests exercise the lease table on a device that is not registered as an MCP connection.
        _h.Leases.Guard = null;
    }

    public void Dispose() => _h.Dispose();

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void Apply_SetsTheValueAndEndsItWithinOneTickAfterTheDeadline()
    {
        _h.Leases.Apply(_device, 0, 0.5F, false, 1000);

        _h.Clock.Advance(Ms(950));
        _device.OutputSnapshot().Should().Equal([(0, 0.5F)]);
        _h.Clock.Advance(Ms(100));

        _device.OutputSnapshot().Should().Equal([(0, 0.5F), (0, 0F)]);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public void Apply_ExpiryComesAtDeadlineNotBefore()
    {
        _h.Leases.Apply(_device, 0, 0.5F, false, 100);

        _h.Clock.Advance(Ms(99));
        _device.OutputSnapshot().Should().HaveCount(1);
        _h.Clock.Advance(Ms(51));

        _device.OutputSnapshot().Last().Should().Be((0, 0F));
    }

    [Fact]
    public void Apply_ReplacingALeaseMovesTheDeadlineAndValue()
    {
        _h.Leases.Apply(_device, 0, 0.3F, false, 1000);
        _h.Clock.Advance(Ms(600));

        _h.Leases.Apply(_device, 0, -0.3F, false, 1000);
        _h.Clock.Advance(Ms(600));

        _device.OutputSnapshot().Should().Equal([(0, 0.3F), (0, -0.3F)], "the first deadline must not stop the replaced lease");
        _h.Clock.Advance(Ms(450));
        _device.OutputSnapshot().Last().Should().Be((0, 0F));
    }

    [Fact]
    public void Apply_ValueZeroStopsAtOnceAndDropsTheLease()
    {
        _h.Leases.Apply(_device, 1, 0.5F, false, 5000);

        var lease = _h.Leases.Apply(_device, 1, 0F, false, 5000);

        lease.Should().BeNull();
        _device.OutputSnapshot().Last().Should().Be((1, 0F));
        _h.Leases.LeaseCount.Should().Be(0);
        _h.Clock.Advance(Ms(6000));
        _device.OutputSnapshot().Should().HaveCount(2, "no second zero write after the lease was dropped");
    }

    [Fact]
    public void Apply_ServoLeaseExpiresToCentreAndIsReportedAsServo()
    {
        var lease = _h.Leases.Apply(_device, 2, 0.5F, true, 200);

        lease!.Servo.Should().BeTrue();
        _h.Clock.Advance(Ms(260));
        _device.OutputSnapshot().Last().Should().Be((2, 0F));
    }

    [Fact]
    public void Apply_AFailingWriteLeavesNoLease()
    {
        _device.FailingChannel = 1;

        Assert.Throws<InvalidOperationException>(() => _h.Leases.Apply(_device, 1, 0.5F, false, 1000));

        _h.Leases.LeaseCount.Should().Be(0);
        _h.Clock.ActiveTimers.Should().Be(0);
    }

    [Fact]
    public void Timer_ExistsOnlyWhileALeaseExists()
    {
        _h.Clock.ActiveTimers.Should().Be(0);

        _h.Leases.Apply(_device, 0, 0.5F, false, 100);
        _h.Clock.ActiveTimers.Should().Be(1);
        _h.Clock.Advance(Ms(200));

        _h.Clock.ActiveTimers.Should().Be(0);
    }

    [Fact]
    public void Expiry_FailingWriteIsRetriedThenTheDeviceIsReportedForDisconnect()
    {
        Device? failed = null;
        _h.Leases.ExpiryFailed += d => failed = d;
        _h.Leases.Apply(_device, 0, 0.5F, false, 100);
        _device.FailAllWrites = true;

        _h.Clock.Advance(Ms(150));
        failed.Should().BeNull("the first failures are retried");
        _h.Clock.Advance(Ms(250));

        failed.Should().BeSameAs(_device);
        _h.Leases.LeaseCount.Should().Be(0);
        _h.Trace.Entries.ReadSince(0, 100).Entries.Select(e => e.Item.Message).Should().Contain(m => m.Contains("lease expiry write failed"));
    }

    [Fact]
    public void Expiry_AFailureThatRecoversEndsTheLeaseWithoutDisconnect()
    {
        var disconnected = false;
        _h.Leases.ExpiryFailed += _ => disconnected = true;
        _h.Leases.Apply(_device, 0, 0.5F, false, 100);
        _device.FailAllWrites = true;
        _h.Clock.Advance(Ms(120));

        _device.FailAllWrites = false;
        _h.Clock.Advance(Ms(100));

        disconnected.Should().BeFalse();
        _device.OutputSnapshot().Last().Should().Be((0, 0F));
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public void Expiry_OfADeviceWhoseLinkIsGoneWritesNothing()
    {
        _h.Leases.Apply(_device, 0, 0.5F, false, 100);
        _device.Force(DeviceState.Disconnected);

        _h.Clock.Advance(Ms(200));

        _device.OutputSnapshot().Should().HaveCount(1);
        _h.Leases.LeaseCount.Should().Be(0);
    }

    [Fact]
    public void Expiry_DoesNotNeedTheUiThread()
    {
        _h.Dispatcher.Blocked = true;
        _h.Leases.Apply(_device, 0, 0.5F, false, 100);

        _h.Clock.Advance(Ms(200));

        _device.OutputSnapshot().Last().Should().Be((0, 0F));
        _h.Dispatcher.Calls.Should().Be(0);
    }

    [Fact]
    public void SetRate_AllowsTwentyCallsPerSecondPerDevice()
    {
        var ok = Enumerable.Range(0, 20).Count(_ => _h.Leases.TryAcquireSetRate("d", out _));

        ok.Should().Be(20);
        _h.Leases.TryAcquireSetRate("d", out var retry).Should().BeFalse();
        retry.Should().BeInRange(1, 100);
        _h.Leases.TryAcquireSetRate("other", out _).Should().BeTrue();
        _h.Clock.Advance(Ms(1000));
        _h.Leases.TryAcquireSetRate("d", out _).Should().BeTrue();
    }

    [Fact]
    public async Task RawHold_EndsWithTheStopActionOnceAndCanBeReplaced()
    {
        var stops = new TaskCompletionSource<string>();
        var count = 0;
        _h.Leases.ArmRawHold(_device, 500, _ => count++);
        _h.Leases.ArmRawHold(_device, 1000, reason =>
        {
            count++;
            stops.TrySetResult(reason);
        });

        _h.Clock.Advance(Ms(600));
        _h.Leases.GetRawHold(_device.Id).Should().NotBeNull("the replaced hold must not end at the old deadline");
        _h.Clock.Advance(Ms(500));

        (await stops.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("hold expired");
        count.Should().Be(1);
        _h.Leases.GetRawHold(_device.Id).Should().BeNull();
    }

    [Fact]
    public void DropDevice_RemovesLeasesAndHoldWithoutWriting()
    {
        _h.Leases.Apply(_device, 0, 0.5F, false, 5000);
        _h.Leases.Apply(_device, 1, 0.5F, false, 5000);
        _h.Leases.ArmRawHold(_device, 5000, _ => { });
        var writes = _device.OutputSnapshot().Length;

        _h.Leases.DropDevice(_device.Id, "test").Should().Be(2);

        _device.OutputSnapshot().Should().HaveCount(writes);
        _h.Leases.HoldCount.Should().Be(0);
    }
}
