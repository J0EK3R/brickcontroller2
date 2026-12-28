// Unit tests of LatestFrameSlot, ReconnectPolicy and StreamHealth.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Streaming;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="LatestFrameSlot"/>.
/// </summary>
public class LatestFrameSlotTests
{
    /// <summary>
    /// Nothing is available before the first publish.
    /// </summary>
    [Fact]
    public void Empty_TryTakeFails()
    {
        var slot = new LatestFrameSlot();

        Assert.False(slot.TryTake(out _));
    }

    /// <summary>
    /// A published frame is taken once, with data and timing intact.
    /// </summary>
    [Fact]
    public void Publish_ThenTake_ReturnsFrameOnce()
    {
        var slot = new LatestFrameSlot();
        slot.Publish([1, 2, 3], 77);

        Assert.True(slot.TryTake(out var frame));
        Assert.Equal(new byte[] { 1, 2, 3 }, frame.Data.ToArray());
        Assert.Equal(77, frame.ArrivalTimestamp);
        Assert.False(slot.TryTake(out _));
    }

    /// <summary>
    /// Unconsumed frames are overwritten and counted, only the newest remains.
    /// </summary>
    [Fact]
    public void Overwrite_KeepsNewest_AndCountsDropped()
    {
        var slot = new LatestFrameSlot();
        slot.Publish([1], 1);
        slot.Publish([2], 2);
        slot.Publish([3, 3], 3);

        Assert.True(slot.TryTake(out var frame));
        Assert.Equal(new byte[] { 3, 3 }, frame.Data.ToArray());
        Assert.Equal(3, slot.Published);
        Assert.Equal(2, slot.Dropped);
    }

    /// <summary>
    /// The frame being read is not touched by the next publish.
    /// </summary>
    [Fact]
    public void FrameInUse_IsNotOverwrittenByPublish()
    {
        var slot = new LatestFrameSlot();
        slot.Publish([9, 9, 9], 1);
        Assert.True(slot.TryTake(out var inUse));

        slot.Publish([5], 2);
        slot.Publish([6], 3);

        Assert.Equal(new byte[] { 9, 9, 9 }, inUse.Data.ToArray());
    }

    /// <summary>
    /// The wait returns after a publish and stays pending without one.
    /// </summary>
    [Fact]
    public async Task WaitAsync_CompletesOnPublish()
    {
        var slot = new LatestFrameSlot();
        var wait = slot.WaitAsync(CancellationToken.None);
        Assert.False(wait.IsCompleted);

        slot.Publish([1], 1);

        await wait.WaitAsync(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// One writer thread and one reader thread: every taken frame is internally consistent and in order.
    /// </summary>
    [Fact]
    public void Stress_ReaderNeverSeesTornFrames()
    {
        var slot = new LatestFrameSlot();
        const int count = 20000;
        var failure = 0;
        var writer = Task.Run(() =>
        {
            var buffer = new byte[2000];
            for (var i = 1; i <= count; i++)
            {
                // A frame is 2000 copies of one value, so a torn frame mixes values.
                Array.Fill(buffer, (byte)(i % 250 + 1));
                slot.Publish(buffer, i);
            }
        });

        long last = 0;
        var done = false;
        while (!done)
        {
            // Check completion before the take so a frame published just before the end is still read.
            done = writer.IsCompleted;
            if (!slot.TryTake(out var frame))
            {
                continue;
            }

            var first = frame.Buffer[0];
            for (var i = 1; i < frame.Length; i++)
            {
                if (frame.Buffer[i] != first)
                {
                    Interlocked.Increment(ref failure);
                    break;
                }
            }

            if (frame.ArrivalTimestamp <= last)
            {
                Interlocked.Increment(ref failure);
            }

            last = frame.ArrivalTimestamp;
        }

        writer.Wait();
        Assert.Equal(0, failure);
        Assert.Equal(count, slot.Published);
    }
}

/// <summary>
/// Tests for <see cref="ReconnectPolicy"/>.
/// </summary>
public class ReconnectPolicyTests
{
    /// <summary>
    /// The delays grow to the 3 s cap and a reset starts over.
    /// </summary>
    [Fact]
    public void Delays_GrowAndCap_ThenReset()
    {
        var policy = new ReconnectPolicy();

        Assert.Equal(TimeSpan.FromMilliseconds(500), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(2), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(3), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(3), policy.NextDelay());

        policy.Reset();

        Assert.Equal(TimeSpan.FromMilliseconds(500), policy.NextDelay());
    }
}

/// <summary>
/// Tests for <see cref="StreamHealth"/>.
/// </summary>
public class StreamHealthTests
{
    /// <summary>
    /// Connecting until the first frame, then Live.
    /// </summary>
    [Fact]
    public void FirstFrame_MakesLive()
    {
        var clock = new ManualTimeProvider();
        var health = new StreamHealth(clock);

        Assert.Equal(StreamState.Connecting, health.Evaluate());
        Assert.Null(health.FrameAge);

        health.OnFrameDecoded(health.Generation);

        Assert.Equal(StreamState.Live, health.Evaluate());
    }

    /// <summary>
    /// Without new frames the state degrades Live, Stale (after 700 ms), Lost (after 3 s).
    /// </summary>
    [Fact]
    public void Age_DegradesState()
    {
        var clock = new ManualTimeProvider();
        var health = new StreamHealth(clock);
        health.OnFrameDecoded(health.Generation);

        clock.Advance(TimeSpan.FromMilliseconds(700));
        Assert.Equal(StreamState.Live, health.Evaluate());

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(StreamState.Stale, health.Evaluate());

        clock.Advance(TimeSpan.FromMilliseconds(2299));
        Assert.Equal(StreamState.Stale, health.Evaluate());

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(StreamState.Lost, health.Evaluate());
    }

    /// <summary>
    /// A new frame restores Live after Lost.
    /// </summary>
    [Fact]
    public void NewFrame_Recovers()
    {
        var clock = new ManualTimeProvider();
        var health = new StreamHealth(clock);
        health.OnFrameDecoded(health.Generation);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(StreamState.Lost, health.Evaluate());

        health.OnFrameDecoded(health.Generation);

        Assert.Equal(StreamState.Live, health.Evaluate());
    }

    /// <summary>
    /// A connection failure is Lost at once, even when the last frame is fresh.
    /// </summary>
    [Fact]
    public void ConnectionFailure_IsLostImmediately()
    {
        var clock = new ManualTimeProvider();
        var health = new StreamHealth(clock);
        health.OnFrameDecoded(health.Generation);

        health.OnConnectionFailed();

        Assert.Equal(StreamState.Lost, health.Evaluate());
    }

    /// <summary>
    /// If no first frame comes within 3 s the state is Lost, not Connecting forever.
    /// </summary>
    [Fact]
    public void NoFirstFrame_BecomesLost()
    {
        var clock = new ManualTimeProvider();
        var health = new StreamHealth(clock);

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(StreamState.Connecting, health.Evaluate());

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(StreamState.Lost, health.Evaluate());
    }

    /// <summary>
    /// Start forgets the previous session.
    /// </summary>
    [Fact]
    public void Start_ResetsToConnecting()
    {
        var clock = new ManualTimeProvider();
        var health = new StreamHealth(clock);
        health.OnFrameDecoded(health.Generation);
        health.OnConnectionFailed();

        health.Start();

        Assert.Equal(StreamState.Connecting, health.Evaluate());
    }

    /// <summary>
    /// A frame that was only received is no picture: nothing becomes Live before a frame was decoded.
    /// </summary>
    [Fact]
    public void ReceivedOnly_IsNotLive()
    {
        var clock = new ManualTimeProvider();
        var health = new StreamHealth(clock);
        health.OnConnectionStarted();

        Assert.Equal(StreamState.Connecting, health.Evaluate());
        Assert.Null(health.FrameAge);
    }

    /// <summary>
    /// A frame of a connection that has failed meanwhile is ignored, the state stays Lost.
    /// </summary>
    [Fact]
    public void FrameOfFailedConnection_IsIgnored()
    {
        var health = new StreamHealth(new ManualTimeProvider());
        health.OnConnectionStarted();
        var oldGeneration = health.Generation;
        health.OnConnectionFailed();

        Assert.False(health.OnFrameDecoded(oldGeneration));

        Assert.Equal(StreamState.Lost, health.Evaluate());
    }

    /// <summary>
    /// After an outage the old picture does not count: Lost until a frame of the new connection was decoded.
    /// </summary>
    [Fact]
    public void Reconnect_NeedsAFrameOfTheNewConnection()
    {
        var health = new StreamHealth(new ManualTimeProvider());
        health.OnConnectionStarted();
        health.OnFrameDecoded(health.Generation);
        var oldGeneration = health.Generation;
        health.OnConnectionFailed();

        health.OnConnectionStarted();
        Assert.Equal(StreamState.Lost, health.Evaluate());
        Assert.False(health.OnFrameDecoded(oldGeneration));
        Assert.Equal(StreamState.Lost, health.Evaluate());

        Assert.True(health.OnFrameDecoded(health.Generation));
        Assert.Equal(StreamState.Live, health.Evaluate());
    }

    /// <summary>
    /// A frame of the previous session cannot make a restarted stream look live.
    /// </summary>
    [Fact]
    public void FrameOfPreviousSession_IsIgnoredAfterStart()
    {
        var health = new StreamHealth(new ManualTimeProvider());
        var oldGeneration = health.Generation;

        health.Start();

        Assert.False(health.OnFrameDecoded(oldGeneration));
        Assert.Equal(StreamState.Connecting, health.Evaluate());
    }
}
