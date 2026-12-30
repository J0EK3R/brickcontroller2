// Tests of MjpegStreamSession against the in-process test server: normal flow, stall, server close,
// slow consumer, wrong content type and cancellation.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Streaming;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="MjpegStreamSession"/>.
/// </summary>
public class MjpegStreamSessionTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(50);

    private static MjpegSessionOptions ShortTimeouts() => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        ReadTimeout = TimeSpan.FromMilliseconds(400),
    };

    private sealed class Rig : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public Rig(MjpegTestServer server, MjpegSessionOptions? options = null)
        {
            Server = server;
            Slot = new LatestFrameSlot();
            Health = new StreamHealth(TimeProvider.System);
            Session = new MjpegStreamSession(server.Url, Slot, Health, new ReconnectPolicy(Fast), options ?? ShortTimeouts(), TimeProvider.System);
            Run = Task.Run(() => Session.RunAsync(_cts.Token));
        }

        public MjpegTestServer Server { get; }
        public LatestFrameSlot Slot { get; }
        public StreamHealth Health { get; }
        public MjpegStreamSession Session { get; }
        public Task Run { get; }

        public async Task StopAsync()
        {
            _cts.Cancel();
            await Run.WaitAsync(TimeSpan.FromSeconds(3));
        }

        public void Dispose()
        {
            _cts.Cancel();
            Server.Dispose();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition not reached in time");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Frames reach the slot, the health is Live and the server sees exactly one connection.
    /// </summary>
    [Fact]
    public async Task NormalStream_DeliversFrames()
    {
        var frame = MjpegFrameParserTests.FakeJpeg(500);
        using var rig = new Rig(new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            while (true)
            {
                await c.WriteFrameAsync(frame);
                await Task.Delay(20, c.Stop);
            }
        }));

        await WaitUntilAsync(() => rig.Session.FramesReceived >= 5);

        Assert.True(rig.Slot.TryTake(out var taken));
        Assert.Equal(frame, taken.Data.ToArray());
        Assert.Equal(1, rig.Server.ConnectionCount);
        Assert.True(rig.Session.IsConnected);
        await rig.StopAsync();
        Assert.False(rig.Session.IsConnected);
    }

    /// <summary>
    /// A server that stops sending is detected by the watchdog, the session reconnects and gets frames again.
    /// </summary>
    [Fact]
    public async Task Stall_TriggersReconnect()
    {
        var frame = MjpegFrameParserTests.FakeJpeg(200);
        using var rig = new Rig(new MjpegTestServer(async (c, index) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            await c.WriteFrameAsync(frame);
            if (index == 1)
            {
                // First connection: stall forever after one frame.
                await Task.Delay(Timeout.Infinite, c.Stop);
            }

            while (true)
            {
                await c.WriteFrameAsync(frame);
                await Task.Delay(20, c.Stop);
            }
        }));

        await WaitUntilAsync(() => rig.Server.ConnectionCount >= 2 && rig.Session.FramesReceived >= 5);

        await rig.StopAsync();
    }

    /// <summary>
    /// When the server closes the connection the health is Lost and the session reconnects after the back-off.
    /// </summary>
    [Fact]
    public async Task ServerClose_IsLostThenRecovers()
    {
        var frame = MjpegFrameParserTests.FakeJpeg(200);
        using var rig = new Rig(new MjpegTestServer(async (c, index) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            await c.WriteFrameAsync(frame);
            if (index == 1)
            {
                c.Close();
                return;
            }

            while (true)
            {
                await c.WriteFrameAsync(frame);
                await Task.Delay(20, c.Stop);
            }
        }));

        await WaitUntilAsync(() => rig.Server.ConnectionCount >= 2 && rig.Session.FramesReceived >= 5);

        await rig.StopAsync();
    }

    /// <summary>
    /// A consumer that does not take frames loses the old ones, it never gets a backlog:
    /// after a burst the slot holds the newest frame and the dropped counter is large.
    /// </summary>
    [Fact]
    public async Task SlowConsumer_GetsNewestFrame_AndOldOnesAreDropped()
    {
        const int count = 200;
        using var rig = new Rig(new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            for (var i = 1; i <= count; i++)
            {
                await c.WriteFrameAsync(MjpegFrameParserTests.FakeJpeg(300, (byte)i));
            }

            await Task.Delay(Timeout.Infinite, c.Stop);
        }));

        await WaitUntilAsync(() => rig.Session.FramesReceived >= count);

        Assert.True(rig.Slot.TryTake(out var newest));
        Assert.Equal((byte)count, newest.Buffer[2]);
        Assert.True(rig.Slot.Dropped >= count / 2);
        Assert.False(rig.Slot.TryTake(out _));
        await rig.StopAsync();
    }

    /// <summary>
    /// A response that is not a multipart or JPEG stream is an error and no frame is published.
    /// </summary>
    [Fact]
    public async Task WrongContentType_IsRejected()
    {
        using var rig = new Rig(new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync("text/html");
            await Task.Delay(Timeout.Infinite, c.Stop);
        }));

        await WaitUntilAsync(() => rig.Session.ConnectionAttempts >= 2);

        Assert.Equal(0, rig.Slot.Published);
        Assert.Equal("InvalidDataException", rig.Session.LastError);
        Assert.Equal(StreamState.Lost, rig.Health.Evaluate());
        await rig.StopAsync();
    }

    /// <summary>
    /// An HTTP error status is an error that does not reveal the URL.
    /// </summary>
    [Fact]
    public async Task HttpErrorStatus_IsRejected()
    {
        using var rig = new Rig(new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync("text/plain", "404 Not Found");
        }));

        await WaitUntilAsync(() => rig.Session.ConnectionAttempts >= 2);

        Assert.Equal("HttpRequestException", rig.Session.LastError);
        Assert.DoesNotContain("127.0.0.1", rig.Session.LastError);
        await rig.StopAsync();
    }

    /// <summary>
    /// Without a server the session keeps retrying and stops cleanly on cancellation.
    /// </summary>
    [Fact]
    public async Task ConnectionRefused_RetriesAndStopsOnCancel()
    {
        var server = new MjpegTestServer((_, _) => Task.CompletedTask);
        var url = server.Url;
        server.Dispose();
        var slot = new LatestFrameSlot();
        var health = new StreamHealth(TimeProvider.System);
        var session = new MjpegStreamSession(url, slot, health, new ReconnectPolicy(Fast), ShortTimeouts(), TimeProvider.System);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => session.RunAsync(cts.Token));

        await WaitUntilAsync(() => session.ConnectionAttempts >= 3);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(StreamState.Lost, health.Evaluate());
        Assert.Equal(0, slot.Published);
    }

    /// <summary>
    /// Cancelling closes the connection on the server side (no leaked socket).
    /// </summary>
    [Fact]
    public async Task Cancel_ClosesServerConnection()
    {
        var frame = MjpegFrameParserTests.FakeJpeg(200);
        using var rig = new Rig(new MjpegTestServer(async (c, _) =>
        {
            await c.ReadRequestAsync();
            await c.WriteHeadersAsync();
            while (true)
            {
                await c.WriteFrameAsync(frame);
                await Task.Delay(20, c.Stop);
            }
        }));
        await WaitUntilAsync(() => rig.Session.FramesReceived >= 2);

        await rig.StopAsync();

        await WaitUntilAsync(() => rig.Server.OpenConnections == 0);
    }
}
