// Owns all running camera streams of the app. Pages come and go, the streams stay while somebody wants them.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Settings;
using BrickController2.UI.Services.Background;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Singleton that runs one stream per camera, however many page views show it. A view announces what it wants to see
/// through a <see cref="CameraLease"/>; a camera nobody wants any more is stopped after a short grace period, so
/// pushing and popping pages (the old page lets go while the new one picks up) does not reconnect. When the app goes to
/// the background every stream is closed at once and the wanted ones are reopened on resume.
/// </summary>
public sealed class CameraStreamHub : IDisposable
{
    /// <summary>
    /// Time a stream keeps running after the last view let go of it.
    /// </summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromMilliseconds(1500);

    private readonly ICameraStreamFactory _factory;
    private readonly IBackgroundService _background;
    private readonly TimeSpan _grace;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly List<CameraLease> _leases = [];
    private bool _asleep;
    private bool _disposed;

    /// <summary>
    /// Creates the hub and follows the app's sleep / resume events.
    /// </summary>
    /// <param name="grace">Keep-alive after the last view left; defaults to <see cref="DefaultGrace"/>.</param>
    public CameraStreamHub(ICameraStreamFactory factory, IBackgroundService background, TimeSpan? grace = null)
    {
        _factory = factory;
        _background = background;
        _grace = grace ?? DefaultGrace;
        _background.ApplicationSleepEvent += OnSleep;
        _background.ApplicationResumeEvent += OnResume;
    }

    /// <summary>
    /// Number of streams whose connection is open or being opened.
    /// </summary>
    public int RunningCount
    {
        get
        {
            lock (_lock)
            {
                return _entries.Values.Count(e => e.Stream.IsRunning);
            }
        }
    }

    /// <summary>
    /// A new lease that wants nothing yet.
    /// </summary>
    public CameraLease CreateLease() => new(this);

    /// <summary>
    /// The player of a camera that some lease wants (null when nobody does).
    /// </summary>
    public StreamPlayer? GetPlayer(string cameraId)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(cameraId, out var entry) ? entry.Stream.Player : null;
        }
    }

    /// <summary>
    /// Stops everything and detaches from the app events.
    /// </summary>
    public void Dispose()
    {
        _background.ApplicationSleepEvent -= OnSleep;
        _background.ApplicationResumeEvent -= OnResume;
        List<Entry> entries;
        lock (_lock)
        {
            _disposed = true;
            entries = _entries.Values.ToList();
            _entries.Clear();
        }

        foreach (var entry in entries)
        {
            entry.GraceCts?.Cancel();
            _ = entry.Stream.StopAsync();
        }
    }

    internal void Register(CameraLease lease)
    {
        lock (_lock)
        {
            _leases.Add(lease);
        }
    }

    internal void Unregister(CameraLease lease)
    {
        lock (_lock)
        {
            _leases.Remove(lease);
        }

        Reconcile();
    }

    /// <summary>
    /// Brings the running streams in line with what the leases want (called after every change).
    /// </summary>
    internal void Reconcile()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var wanted = _leases.SelectMany(l => l.Wanted).GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
            foreach (var camera in wanted.Values)
            {
                EnsureEntry(camera);
            }

            foreach (var entry in _entries.Values.ToList())
            {
                entry.Wanted = wanted.ContainsKey(entry.Camera.Id);
                ApplyLocked(entry);
            }
        }
    }

    /// <summary>
    /// Creates the stream of a camera, or replaces it when the camera's URL was edited meanwhile.
    /// </summary>
    private void EnsureEntry(CameraEntry camera)
    {
        if (_entries.TryGetValue(camera.Id, out var existing))
        {
            if (existing.Camera.Url == camera.Url)
            {
                return;
            }

            // The address changed: the old connection is useless.
            existing.GraceCts?.Cancel();
            existing.Work = existing.Work.ContinueWith(_ => existing.Stream.StopAsync(), TaskScheduler.Default).Unwrap();
        }

        _entries[camera.Id] = new Entry(camera, _factory.Create(camera));
    }

    /// <summary>
    /// Decides for one entry whether its stream runs now, is on its grace period or is stopped. Caller holds the lock.
    /// </summary>
    private void ApplyLocked(Entry entry)
    {
        if (entry.Wanted && !_asleep)
        {
            entry.GraceCts?.Cancel();
            entry.GraceCts = null;
            QueueLocked(entry, e =>
            {
                e.Stream.Start();
                return Task.CompletedTask;
            });
            return;
        }

        if (_asleep)
        {
            // Closed at once; a camera nobody wants is forgotten, a wanted one is reopened on resume.
            entry.GraceCts?.Cancel();
            entry.GraceCts = null;
            QueueLocked(entry, e => e.Stream.StopAsync());
            if (!entry.Wanted)
            {
                _entries.Remove(entry.Camera.Id);
            }

            return;
        }

        // Nobody wants it, the app is awake: wait out the grace period (once), then stop and forget it.
        if (entry.GraceCts is null)
        {
            var cts = new CancellationTokenSource();
            entry.GraceCts = cts;
            _ = ExpireAsync(entry, cts);
        }
    }

    private async Task ExpireAsync(Entry entry, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_grace, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_lock)
        {
            if (entry.GraceCts != cts || entry.Wanted)
            {
                return;
            }

            if (_entries.TryGetValue(entry.Camera.Id, out var current) && current == entry)
            {
                _entries.Remove(entry.Camera.Id);
            }

            QueueLocked(entry, e => e.Stream.StopAsync());
        }
    }

    /// <summary>
    /// Chains an action behind the earlier work of the entry, so starts and stops never overlap.
    /// </summary>
    private static void QueueLocked(Entry entry, Func<Entry, Task> action)
    {
        entry.Work = entry.Work.ContinueWith(_ => action(entry), TaskScheduler.Default).Unwrap();
    }

    private void OnSleep(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            _asleep = true;
        }

        Reconcile();
    }

    private void OnResume(object? sender, EventArgs e) => Wake();

    /// <summary>
    /// Ends the sleep state. Called on the app's resume event and by a panel that was just put on screen: after the
    /// system destroyed the activity (back from the root page) the app comes back with a new window and no resume
    /// event, and a panel on screen proves that the app is in the foreground.
    /// </summary>
    public void Wake()
    {
        lock (_lock)
        {
            if (!_asleep)
            {
                return;
            }

            _asleep = false;
        }

        Reconcile();
    }

    private sealed class Entry(CameraEntry camera, ICameraStream stream)
    {
        public CameraEntry Camera { get; } = camera;

        public ICameraStream Stream { get; } = stream;

        public bool Wanted { get; set; }

        public CancellationTokenSource? GraceCts { get; set; }

        public Task Work { get; set; } = Task.CompletedTask;
    }
}

/// <summary>
/// What one view wants to see. Disposing the lease (view gone) withdraws the wish.
/// </summary>
public sealed class CameraLease : IDisposable
{
    private readonly CameraStreamHub _hub;
    private IReadOnlyList<CameraEntry> _wanted = [];

    internal CameraLease(CameraStreamHub hub)
    {
        _hub = hub;
        hub.Register(this);
    }

    /// <summary>
    /// The cameras this lease wants running.
    /// </summary>
    internal IReadOnlyList<CameraEntry> Wanted => Volatile.Read(ref _wanted);

    /// <summary>
    /// Replaces the wish (an empty list = nothing, e.g. panel closed or page not visible).
    /// </summary>
    public void SetWanted(IEnumerable<CameraEntry> cameras)
    {
        Volatile.Write(ref _wanted, cameras.ToList());
        _hub.Reconcile();
    }

    /// <summary>
    /// Withdraws the wish and the lease.
    /// </summary>
    public void Dispose()
    {
        Volatile.Write(ref _wanted, []);
        _hub.Unregister(this);
    }
}
