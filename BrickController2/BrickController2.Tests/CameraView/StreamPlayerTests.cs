// Tests of StreamPlayer: decoded frames reach the subscriber, and are released at once when nobody listens.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Streaming;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="StreamPlayer"/> with a fake decoder against the in-process test server.
/// </summary>
public class StreamPlayerTests
{
    /// <summary>
    /// Decoder that returns a tracked frame without decoding anything.
    /// </summary>
    private sealed class FakeDecoder : IFrameDecoder
    {
        private int _created;
        private int _disposed;

        public int Created => Volatile.Read(ref _created);

        public int Disposed => Volatile.Read(ref _disposed);

        public IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg)
        {
            Interlocked.Increment(ref _created);
            return new FakeFrame(() => Interlocked.Increment(ref _disposed));
        }
    }

    private sealed class FakeFrame(Action onRelease) : IDecodedFrame
    {
        private int _references = 1;

        public int Width => 640;

        public int Height => 480;

        public void AddReference() => Interlocked.Increment(ref _references);

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _references) == 0)
            {
                onRelease();
            }
        }
    }

    private static MjpegTestServer ServerWithFrames()
    {
        var frame = MjpegFrameParserTests.FakeJpeg(500);
        return new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            while (true)
            {
                await c.WriteFrameAsync(frame);
                await Task.Delay(20, c.Stop);
            }
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition not reached in time");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// A subscriber receives decoded frames and owns them.
    /// </summary>
    [Fact]
    public async Task Subscriber_ReceivesDecodedFrames()
    {
        using var server = ServerWithFrames();
        var decoder = new FakeDecoder();
        var player = new StreamPlayer(decoder, TimeProvider.System);
        var received = 0;
        player.FrameDecoded += frame =>
        {
            Interlocked.Increment(ref received);
            frame.Dispose();
        };

        player.Start(server.Url);
        await WaitUntilAsync(() => Volatile.Read(ref received) >= 3);
        await player.StopAsync();

        Assert.True(decoder.Created >= 3);
    }

    /// <summary>
    /// Without a subscriber every decoded frame is released immediately (the decoder's pool must not run dry).
    /// </summary>
    [Fact]
    public async Task NoSubscriber_ReleasesFrames()
    {
        using var server = ServerWithFrames();
        var decoder = new FakeDecoder();
        var player = new StreamPlayer(decoder, TimeProvider.System);

        player.Start(server.Url);
        await WaitUntilAsync(() => decoder.Created >= 3);
        await player.StopAsync();

        Assert.Equal(decoder.Created, decoder.Disposed);
    }

    /// <summary>
    /// Two subscribers (old and new page view during a page change) share one frame: it is released once, after both let go.
    /// </summary>
    [Fact]
    public async Task TwoSubscribers_ShareFrame_ReleasedAfterBoth()
    {
        using var server = ServerWithFrames();
        var decoder = new FakeDecoder();
        var player = new StreamPlayer(decoder, TimeProvider.System);
        var first = new System.Collections.Concurrent.ConcurrentQueue<IDecodedFrame>();
        var second = new System.Collections.Concurrent.ConcurrentQueue<IDecodedFrame>();
        player.FrameDecoded += first.Enqueue;
        player.FrameDecoded += second.Enqueue;

        player.Start(server.Url);
        await WaitUntilAsync(() => first.Count >= 3 && second.Count >= 3);
        await player.StopAsync();

        // Nothing is released while the holders still have their reference.
        var held = decoder.Created;
        Assert.Equal(0, decoder.Disposed);
        foreach (var frame in first)
        {
            frame.Dispose();
        }

        Assert.Equal(0, decoder.Disposed);
        foreach (var frame in second)
        {
            frame.Dispose();
        }

        Assert.Equal(held, decoder.Disposed);
    }

    /// <summary>
    /// Decoder that throws for every frame (Skia / out of memory / JNI failure).
    /// </summary>
    private sealed class ThrowingDecoder : IFrameDecoder
    {
        public IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg) => throw new InvalidOperationException("decoder failed");
    }

    /// <summary>
    /// Decoder whose first call waits until the test lets it go (a frame that is in flight).
    /// </summary>
    private sealed class GatedDecoder : IFrameDecoder
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private int _calls;

        public bool Entered => _entered.IsSet;

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _release.Set();

        public IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _entered.Set();
                _release.Wait(TimeSpan.FromSeconds(5));
            }

            return new FakeFrame(() => { });
        }
    }

    /// <summary>
    /// A throwing decoder keeps the pump alive, the stream is never Live and the failure is recorded (type only).
    /// </summary>
    [Fact]
    public async Task ThrowingDecoder_NeverLive_PumpKeepsRunning()
    {
        using var server = ServerWithFrames();
        var player = new StreamPlayer(new ThrowingDecoder(), TimeProvider.System);

        player.Start(server.Url);
        await WaitUntilAsync(() => player.Session!.FramesReceived >= 10);

        Assert.NotEqual(StreamState.Live, player.Health.Evaluate());
        Assert.Equal(nameof(InvalidOperationException), player.LastError);
        await player.StopAsync();
        Assert.False(player.IsRunning);
    }

    /// <summary>
    /// A subscriber that throws does not stop the loop, its reference is released and the others still get the frames.
    /// </summary>
    [Fact]
    public async Task ThrowingSubscriber_DoesNotStopTheOthers()
    {
        using var server = ServerWithFrames();
        var decoder = new FakeDecoder();
        var player = new StreamPlayer(decoder, TimeProvider.System);
        var received = 0;
        player.FrameDecoded += _ => throw new InvalidOperationException("surface failed");
        player.FrameDecoded += frame =>
        {
            Interlocked.Increment(ref received);
            frame.Dispose();
        };

        player.Start(server.Url);
        await WaitUntilAsync(() => Volatile.Read(ref received) >= 5);

        Assert.Equal(StreamState.Live, player.Health.Evaluate());
        await player.StopAsync();
        Assert.Equal(decoder.Created, decoder.Disposed);
    }

    /// <summary>
    /// When every subscriber fails, the frame is not displayed anywhere and the stream is not reported Live.
    /// </summary>
    [Fact]
    public async Task AllSubscribersThrow_NotLive()
    {
        using var server = ServerWithFrames();
        var decoder = new FakeDecoder();
        var player = new StreamPlayer(decoder, TimeProvider.System);
        player.FrameDecoded += _ => throw new InvalidOperationException("surface failed");

        player.Start(server.Url);
        await WaitUntilAsync(() => decoder.Created >= 5);

        Assert.NotEqual(StreamState.Live, player.Health.Evaluate());
        await player.StopAsync();
    }

    /// <summary>
    /// A frame that was received before the connection broke and is decoded after it must neither reach a subscriber
    /// nor make the stream look live again.
    /// </summary>
    [Fact]
    public async Task FrameInFlightDuringOutage_IsDiscarded()
    {
        var frame = MjpegFrameParserTests.FakeJpeg(500);
        using var server = new MjpegTestServer(async (c, _) =>
        {
            // One frame, then silence: the connection itself is fine, so only the in-flight frame matters.
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            await c.WriteFrameAsync(frame);
            await Task.Delay(Timeout.Infinite, c.Stop);
        });
        var decoder = new GatedDecoder();
        var player = new StreamPlayer(decoder, TimeProvider.System);
        var delivered = 0;
        player.FrameDecoded += frame =>
        {
            Interlocked.Increment(ref delivered);
            frame.Dispose();
        };

        player.Start(server.Url);
        await WaitUntilAsync(() => decoder.Entered);
        // The connection fails while the first frame is still being decoded.
        player.Health.OnConnectionFailed();
        decoder.Release();
        await Task.Delay(100);

        Assert.Equal(0, Volatile.Read(ref delivered));
        Assert.Equal(StreamState.Lost, player.Health.Evaluate());
        await player.StopAsync();
    }

    /// <summary>
    /// After a restart the stream is Connecting at once (before the session had any chance to run) and a frame left in
    /// the slot by the previous run is not decoded.
    /// </summary>
    [Fact]
    public async Task Restart_ForgetsThePreviousRun()
    {
        using var server = ServerWithFrames();
        var decoder = new FakeDecoder();
        var player = new StreamPlayer(decoder, TimeProvider.System);
        player.FrameDecoded += frame => frame.Dispose();
        player.Start(server.Url);
        await WaitUntilAsync(() => player.Health.Evaluate() == StreamState.Live);
        await player.StopAsync();
        // A frame of the old run is waiting in the slot.
        player.Slot.Publish([1, 2, 3], 1, player.Health.Generation);
        var decodedBefore = decoder.Created;

        using var silent = new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            await Task.Delay(Timeout.Infinite, c.Stop);
        });
        player.Start(silent.Url);

        Assert.Equal(StreamState.Connecting, player.Health.Evaluate());
        await Task.Delay(300);
        Assert.Equal(decodedBefore, decoder.Created);
        Assert.NotEqual(StreamState.Live, player.Health.Evaluate());
        await player.StopAsync();
    }
}
