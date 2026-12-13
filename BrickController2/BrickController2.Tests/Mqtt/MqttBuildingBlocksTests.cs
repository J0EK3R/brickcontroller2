using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Channels;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Backoff, outgoing queue and log rate limiter.
/// </summary>
public class MqttBuildingBlocksTests
{
    [Fact]
    public void Backoff_DoublesUpTo60Seconds_AndResets()
    {
        var backoff = new ReconnectBackoff(() => 0.5); // 0.5 = no jitter

        var delays = Enumerable.Range(0, 9).Select(_ => backoff.Next().TotalSeconds).ToArray();

        delays.Should().Equal(1, 2, 4, 8, 16, 32, 60, 60, 60);
        backoff.Reset();
        backoff.Next().TotalSeconds.Should().Be(1);
    }

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(0.999999, 1.2)]
    public void Backoff_JitterStaysWithinTwentyPercent(double random, double factor)
    {
        var backoff = new ReconnectBackoff(() => random);

        backoff.Next().TotalSeconds.Should().BeApproximately(factor, 0.001);
    }

    [Fact]
    public void Queue_IgnoresMessagesUntilActive()
    {
        var queue = new OutgoingQueue();

        queue.Enqueue(new MqttOutgoing("a", "1", 0, false));
        queue.Reader.TryRead(out _).Should().BeFalse();

        queue.SetActive(true);
        queue.Enqueue(new MqttOutgoing("a", "1", 0, false));
        queue.Reader.TryRead(out var message).Should().BeTrue();
        message.Topic.Should().Be("a");
    }

    [Fact]
    public void Queue_IsBounded_DropsTheOldest_AndCountsTheLoss()
    {
        var queue = new OutgoingQueue();
        queue.SetActive(true);

        for (var i = 0; i < OutgoingQueue.Capacity + 25; i++)
        {
            queue.Enqueue(new MqttOutgoing("t", i.ToString(), 0, false));
        }

        var all = new List<MqttOutgoing>();
        while (queue.Reader.TryRead(out var message))
        {
            all.Add(message);
        }

        all.Should().HaveCount(OutgoingQueue.Capacity);
        all[0].Payload.Should().Be("25");
        queue.TakeDropped().Should().Be(25);
        queue.TakeDropped().Should().Be(0);
    }

    [Fact]
    public void Queue_Deactivating_EmptiesItAndClearsTheConnectedFlag()
    {
        var queue = new OutgoingQueue();
        queue.SetActive(true);
        queue.SetConnected(true);
        queue.Enqueue(new MqttOutgoing("t", "x", 0, false));

        queue.SetActive(false);

        queue.IsConnected.Should().BeFalse();
        queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public void RateLimiter_AllowsTheLimitPerSecond_ThenReportsTheDropsOnce()
    {
        var clock = new FakeClock();
        var limiter = new LogRateLimiter(clock, limit: 3);

        var results = Enumerable.Range(0, 5).Select(_ => limiter.TryAcquire(out _)).ToArray();
        results.Should().Equal(true, true, true, false, false);

        clock.Advance(TimeSpan.FromSeconds(1));
        limiter.TryAcquire(out var dropped).Should().BeTrue();
        dropped.Should().Be(2);
        limiter.TryAcquire(out dropped).Should().BeTrue();
        dropped.Should().Be(0);
    }
}
