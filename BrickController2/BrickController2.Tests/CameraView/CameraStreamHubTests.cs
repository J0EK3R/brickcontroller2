// Tests of the camera stream hub: sharing, grace period, app sleep / resume, address changes.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Settings;
using BrickController2.CameraView.Streaming;
using BrickController2.UI.Services.Background;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="CameraStreamHub"/> with fake streams (no network).
/// </summary>
public class CameraStreamHubTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(150);

    private sealed class NoDecoder : IFrameDecoder
    {
        public IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg) => null;
    }

    private sealed class FakeStream(CameraEntry camera) : ICameraStream
    {
        private int _starts;
        private int _stops;
        private int _running;

        public CameraEntry Camera { get; } = camera;

        public StreamPlayer Player { get; } = new(new NoDecoder(), TimeProvider.System);

        public int Starts => Volatile.Read(ref _starts);

        public int Stops => Volatile.Read(ref _stops);

        public bool IsRunning => Volatile.Read(ref _running) == 1;

        public void Start()
        {
            if (Interlocked.Exchange(ref _running, 1) == 0)
            {
                Interlocked.Increment(ref _starts);
            }
        }

        public Task StopAsync()
        {
            if (Interlocked.Exchange(ref _running, 0) == 1)
            {
                Interlocked.Increment(ref _stops);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeFactory : ICameraStreamFactory
    {
        public List<FakeStream> Created { get; } = [];

        public ICameraStream Create(CameraEntry camera)
        {
            var stream = new FakeStream(camera);
            lock (Created)
            {
                Created.Add(stream);
            }

            return stream;
        }
    }

    private sealed class FakeBackground : IBackgroundService
    {
        public event EventHandler<EventArgs>? ApplicationSleepEvent;

        public event EventHandler<EventArgs>? ApplicationResumeEvent;

        public void Sleep() => ApplicationSleepEvent?.Invoke(this, EventArgs.Empty);

        public void Resume() => ApplicationResumeEvent?.Invoke(this, EventArgs.Empty);
    }

    private static CameraEntry Cam(string name, string? url = null) => new(name, name, url ?? $"http://h/{name}");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition not reached in time");
            await Task.Delay(5);
        }
    }

    private static (CameraStreamHub Hub, FakeFactory Factory, FakeBackground Background) Create()
    {
        var factory = new FakeFactory();
        var background = new FakeBackground();
        return (new CameraStreamHub(factory, background, Grace), factory, background);
    }

    /// <summary>
    /// A wanted camera starts; nothing is created for cameras nobody wants.
    /// </summary>
    [Fact]
    public async Task WantedCamera_Starts()
    {
        var (hub, factory, _) = Create();
        using var lease = hub.CreateLease();

        lease.SetWanted([Cam("a")]);

        await WaitUntilAsync(() => hub.RunningCount == 1);
        Assert.Single(factory.Created);
        Assert.NotNull(hub.GetPlayer("a"));
        Assert.Null(hub.GetPlayer("b"));
    }

    /// <summary>
    /// Two views of the same camera share one stream.
    /// </summary>
    [Fact]
    public async Task TwoLeases_ShareOneStream()
    {
        var (hub, factory, _) = Create();
        using var one = hub.CreateLease();
        using var two = hub.CreateLease();

        one.SetWanted([Cam("a")]);
        two.SetWanted([Cam("a")]);

        await WaitUntilAsync(() => hub.RunningCount == 1);
        Assert.Single(factory.Created);
        Assert.Same(hub.GetPlayer("a"), factory.Created[0].Player);
    }

    /// <summary>
    /// Page change: the old view lets go and the new one picks up within the grace period, so nothing reconnects.
    /// </summary>
    [Fact]
    public async Task PushPop_DoesNotReconnect()
    {
        var (hub, factory, _) = Create();
        var oldPage = hub.CreateLease();
        oldPage.SetWanted([Cam("a")]);
        await WaitUntilAsync(() => hub.RunningCount == 1);

        oldPage.SetWanted([]);
        using var newPage = hub.CreateLease();
        await Task.Delay(Grace / 3);
        newPage.SetWanted([Cam("a")]);
        await Task.Delay(Grace * 3);

        Assert.Single(factory.Created);
        Assert.Equal(1, factory.Created[0].Starts);
        Assert.Equal(0, factory.Created[0].Stops);
        Assert.Equal(1, hub.RunningCount);
    }

    /// <summary>
    /// Nobody wants a camera any more: it keeps running during the grace period and stops after it.
    /// </summary>
    [Fact]
    public async Task Unwanted_StopsAfterGrace()
    {
        var (hub, factory, _) = Create();
        using var lease = hub.CreateLease();
        lease.SetWanted([Cam("a")]);
        await WaitUntilAsync(() => hub.RunningCount == 1);

        lease.SetWanted([]);
        await Task.Delay(Grace / 3);
        Assert.Equal(1, hub.RunningCount);

        await WaitUntilAsync(() => hub.RunningCount == 0);
        Assert.Equal(1, factory.Created[0].Stops);
        Assert.Null(hub.GetPlayer("a"));
    }

    /// <summary>
    /// Disposing the last lease (page gone without a Disappearing call) also ends the stream.
    /// </summary>
    [Fact]
    public async Task DisposedLease_ReleasesStream()
    {
        var (hub, _, _) = Create();
        var lease = hub.CreateLease();
        lease.SetWanted([Cam("a")]);
        await WaitUntilAsync(() => hub.RunningCount == 1);

        lease.Dispose();

        await WaitUntilAsync(() => hub.RunningCount == 0);
    }

    /// <summary>
    /// Going to the background stops at once (no grace); returning restarts what is wanted.
    /// </summary>
    [Fact]
    public async Task Sleep_StopsAtOnce_ResumeRestarts()
    {
        var (hub, factory, background) = Create();
        using var lease = hub.CreateLease();
        lease.SetWanted([Cam("a")]);
        await WaitUntilAsync(() => hub.RunningCount == 1);

        background.Sleep();
        await WaitUntilAsync(() => hub.RunningCount == 0);
        Assert.Equal(1, factory.Created[0].Stops);

        background.Resume();
        await WaitUntilAsync(() => hub.RunningCount == 1);
        Assert.Single(factory.Created);
        Assert.Equal(2, factory.Created[0].Starts);
    }

    /// <summary>
    /// A wish that arrives while the app sleeps does not start anything until it resumes.
    /// </summary>
    [Fact]
    public async Task WishWhileAsleep_WaitsForResume()
    {
        var (hub, factory, background) = Create();
        using var lease = hub.CreateLease();
        background.Sleep();

        lease.SetWanted([Cam("a")]);
        await Task.Delay(50);
        Assert.Equal(0, hub.RunningCount);

        background.Resume();
        await WaitUntilAsync(() => hub.RunningCount == 1);
        Assert.Single(factory.Created);
    }

    /// <summary>
    /// A panel that comes on screen wakes a hub that missed the resume event (activity recreated after back from the root page).
    /// </summary>
    [Fact]
    public async Task Wake_WithoutResumeEvent_StartsWishedStreams()
    {
        var (hub, factory, background) = Create();
        using var lease = hub.CreateLease();
        background.Sleep();
        lease.SetWanted([Cam("a")]);
        await Task.Delay(50);
        Assert.Equal(0, hub.RunningCount);

        hub.Wake();

        await WaitUntilAsync(() => hub.RunningCount == 1);
        Assert.Single(factory.Created);
    }

    /// <summary>
    /// Several cameras run independently, each with one stream.
    /// </summary>
    [Fact]
    public async Task SeveralCameras_OneStreamEach()
    {
        var (hub, factory, _) = Create();
        using var lease = hub.CreateLease();

        lease.SetWanted([Cam("a"), Cam("b")]);
        await WaitUntilAsync(() => hub.RunningCount == 2);
        lease.SetWanted([Cam("b")]);
        await WaitUntilAsync(() => hub.RunningCount == 1);

        Assert.Equal(2, factory.Created.Count);
        Assert.True(factory.Created.Single(s => s.Camera.Id == "b").IsRunning);
        Assert.False(factory.Created.Single(s => s.Camera.Id == "a").IsRunning);
    }

    /// <summary>
    /// A changed address of a wanted camera replaces its stream.
    /// </summary>
    [Fact]
    public async Task ChangedUrl_ReplacesStream()
    {
        var (hub, factory, _) = Create();
        using var lease = hub.CreateLease();
        lease.SetWanted([Cam("a", "http://h/old")]);
        await WaitUntilAsync(() => hub.RunningCount == 1);

        lease.SetWanted([Cam("a", "http://h/new")]);

        await WaitUntilAsync(() => factory.Created.Count == 2 && factory.Created[0].Stops == 1 && factory.Created[1].IsRunning);
        Assert.Equal("http://h/new", factory.Created[1].Camera.Url);
    }

    /// <summary>
    /// Disposing the hub stops every stream and detaches from the app events.
    /// </summary>
    [Fact]
    public async Task Dispose_StopsEverything()
    {
        var (hub, factory, background) = Create();
        using var lease = hub.CreateLease();
        lease.SetWanted([Cam("a")]);
        await WaitUntilAsync(() => hub.RunningCount == 1);

        hub.Dispose();

        await WaitUntilAsync(() => !factory.Created[0].IsRunning);
        background.Resume();
        await Task.Delay(30);
        Assert.False(factory.Created[0].IsRunning);
    }
}
