// Unit tests of the early connect failure bookkeeping of MKControlPlusConnectAttempt (which connect failures count as a
// lost link that is worth a retry). A manual clock is used, so the tests contain no wall-clock assertions.

using BrickController2.DeviceManagement.MouldKing;
using FluentAssertions;
using System;
using System.Threading;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// <see cref="MKControlPlusConnectAttempt.ConnectFailedWithin"/>.
/// </summary>
public class MKControlPlusConnectAttemptTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Runs a platform connect of the given length on a manual clock and reports its end.
    /// </summary>
    private static MKControlPlusConnectAttempt Attempt(ManualTimeProvider time, CancellationToken caller, double seconds, bool gotServices, Action? beforeEnd = null)
    {
        var attempt = new MKControlPlusConnectAttempt(caller, null, time);
        attempt.MarkConnectStarted();
        time.Advance(TimeSpan.FromSeconds(seconds));
        beforeEnd?.Invoke();
        attempt.MarkConnectEnded(gotServices);
        return attempt;
    }

    [Fact]
    public void FastFailureWithoutServices_Counts()
    {
        using var attempt = Attempt(new ManualTimeProvider(), CancellationToken.None, 1, gotServices: false);

        attempt.ConnectFailedWithin(Limit).Should().BeTrue();
    }

    [Fact]
    public void SlowFailure_DoesNotCount()
    {
        using var attempt = Attempt(new ManualTimeProvider(), CancellationToken.None, 3, gotServices: false);

        attempt.ConnectFailedWithin(Limit).Should().BeFalse("exactly the limit is already slow");
    }

    [Fact]
    public void ConnectWithServices_DoesNotCount()
    {
        using var attempt = Attempt(new ManualTimeProvider(), CancellationToken.None, 1, gotServices: true);

        attempt.ConnectFailedWithin(Limit).Should().BeFalse();
    }

    [Fact]
    public void ConnectThatNeverEnded_DoesNotCount()
    {
        using var attempt = new MKControlPlusConnectAttempt(CancellationToken.None, null, new ManualTimeProvider());
        attempt.MarkConnectStarted();

        attempt.ConnectFailedWithin(Limit).Should().BeFalse();
    }

    [Fact]
    public void ConnectEndedWithoutStart_DoesNotCount()
    {
        using var attempt = new MKControlPlusConnectAttempt(CancellationToken.None, null, new ManualTimeProvider());
        attempt.MarkConnectEnded(gotServices: false);

        attempt.ConnectFailedWithin(Limit).Should().BeFalse();
    }

    [Fact]
    public void FailureAfterACancel_DoesNotCount()
    {
        // a cancelled connect (caller, deadline or disconnect) ends without services too, but is no lost link
        using var cts = new CancellationTokenSource();
        using var attempt = Attempt(new ManualTimeProvider(), cts.Token, 1, gotServices: false, beforeEnd: cts.Cancel);

        attempt.ConnectFailedWithin(Limit).Should().BeFalse();
    }
}
