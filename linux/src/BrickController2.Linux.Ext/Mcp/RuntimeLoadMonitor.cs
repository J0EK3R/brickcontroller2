// RuntimeLoadMonitor: continuous measurement of thread-pool and timer delays of the Linux host (diagnostics only).
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Diagnostics;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.Ext.Mcp;

/// <summary>
/// Samples the runtime every 50 ms from a dedicated background thread (never from the pool, so the sampler itself cannot be
/// starved): it measures its own sleep lateness (operating system), the time a freshly queued pool work item waits until a
/// pool thread runs it (starvation), the lateness of a Task.Delay continuation (timer + pool) and the pool counters.
/// A stall over 300 ms is logged once with the counters at that moment.
/// </summary>
public sealed class RuntimeLoadMonitor : IRuntimeLoadDiagnostics, IDisposable
{
    private const int SampleMs = 50;
    private const double StallMs = 300;

    private readonly ILogger<RuntimeLoadMonitor> _logger;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;

    // longest values (under _lock)
    private double _poolLatency, _sleepLateness, _timerLateness;
    private DateTimeOffset? _poolLatencyAt, _sleepLatenessAt, _timerLatenessAt;
    private long _maxPending, _stalls, _stallsBusy;
    private int _maxThreads;

    // a probe in flight: when it was queued and whether the pool was fully busy then
    private long _probeQueuedAt;
    private bool _probeBusyPool;

    /// <summary>
    /// Creates the monitor and starts its thread.
    /// </summary>
    public RuntimeLoadMonitor(ILogger<RuntimeLoadMonitor> logger)
    {
        _logger = logger;
        _thread = new Thread(Run) { IsBackground = true, Name = "bc2-runtime-load" };
        _thread.Start();
    }

    /// <inheritdoc />
    public RuntimeLoadSnapshot GetSnapshot()
    {
        ThreadPool.GetMinThreads(out var minWorkers, out _);
        lock (_lock)
        {
            return new RuntimeLoadSnapshot(
                _poolLatency, _poolLatencyAt, _sleepLateness, _sleepLatenessAt, _timerLateness, _timerLatenessAt,
                _maxPending, _maxThreads, ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount, minWorkers, _stalls, _stallsBusy);
        }
    }

    /// <inheritdoc />
    public void Reset()
    {
        lock (_lock)
        {
            _poolLatency = _sleepLateness = _timerLateness = 0;
            _poolLatencyAt = _sleepLatenessAt = _timerLatenessAt = null;
            _maxPending = _stalls = _stallsBusy = 0;
            _maxThreads = 0;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Cancel();
        _thread.Join(1000);
        _stop.Dispose();
    }

    /// <summary>
    /// The sampling loop: sleeps, queues a probe on the pool, starts a Task.Delay probe and reads the counters.
    /// </summary>
    private void Run()
    {
        long timerStart = 0;
        Task? timerProbe = null;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                SampleOnce(ref timerStart, ref timerProbe);
            }
            catch (Exception ex)
            {
                // diagnostics must never take the process down: note it and keep sampling
                _logger.LogDebug(ex, "Runtime load sample failed");
                Thread.Sleep(SampleMs); // no busy loop if the failure repeats
            }
        }
    }

    /// <summary>
    /// One sampling step: sleeps, then reads the counters and starts the probes.
    /// </summary>
    private void SampleOnce(ref long timerStart, ref Task? timerProbe)
    {
        var before = Stopwatch.GetTimestamp();
        Thread.Sleep(SampleMs);
        var sleepLate = Math.Max(Stopwatch.GetElapsedTime(before).TotalMilliseconds - SampleMs, 0);

        var threads = ThreadPool.ThreadCount;
        var pending = ThreadPool.PendingWorkItemCount;
        Record(sleepLate, threads, pending);

        // one probe of each kind at a time, so a stall does not pile up probes
        if (Interlocked.Read(ref _probeQueuedAt) == 0)
        {
            _probeBusyPool = pending > 0;
            Interlocked.Exchange(ref _probeQueuedAt, Stopwatch.GetTimestamp());
            ThreadPool.UnsafeQueueUserWorkItem(static state => ((RuntimeLoadMonitor)state!).PoolProbeRan(), this);
        }

        if (timerProbe is null || timerProbe.IsCompleted)
        {
            if (timerProbe is not null)
            {
                RecordTimer(Math.Max(Stopwatch.GetElapsedTime(timerStart).TotalMilliseconds - 100, 0));
            }

            timerStart = Stopwatch.GetTimestamp();
            timerProbe = Task.Delay(100);
        }
    }

    /// <summary>
    /// Runs on a pool thread: how long did the probe wait in the queue?
    /// </summary>
    private void PoolProbeRan()
    {
        try
        {
            MeasurePoolProbe();
        }
        catch (Exception ex)
        {
            // an exception on a pool thread would end the process
            _logger.LogDebug(ex, "Runtime load probe failed");
        }
    }

    private void MeasurePoolProbe()
    {
        var waited = Stopwatch.GetElapsedTime(Interlocked.Exchange(ref _probeQueuedAt, 0)).TotalMilliseconds;
        var busyPool = _probeBusyPool;
        lock (_lock)
        {
            if (waited > _poolLatency)
            {
                _poolLatency = waited;
                _poolLatencyAt = DateTimeOffset.UtcNow;
            }

            if (waited > StallMs)
            {
                _stalls++;
                if (busyPool)
                {
                    _stallsBusy++;
                }
            }
        }

        if (waited > StallMs)
        {
            _logger.LogWarning(
                "Thread pool stall: a work item waited {Waited:F0} ms (threads {Threads}, pending {Pending}, minimum {Min})",
                waited, ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount, MinThreads());
        }
    }

    private static int MinThreads()
    {
        ThreadPool.GetMinThreads(out var workers, out _);
        return workers;
    }

    private void RecordTimer(double lateness)
    {
        lock (_lock)
        {
            if (lateness > _timerLateness)
            {
                _timerLateness = lateness;
                _timerLatenessAt = DateTimeOffset.UtcNow;
            }

            if (lateness > StallMs)
            {
                _stalls++;
            }
        }
    }

    private void Record(double sleepLate, int threads, long pending)
    {
        lock (_lock)
        {
            if (sleepLate > _sleepLateness)
            {
                _sleepLateness = sleepLate;
                _sleepLatenessAt = DateTimeOffset.UtcNow;
            }

            _maxPending = Math.Max(_maxPending, pending);
            _maxThreads = Math.Max(_maxThreads, threads);
        }
    }
}
