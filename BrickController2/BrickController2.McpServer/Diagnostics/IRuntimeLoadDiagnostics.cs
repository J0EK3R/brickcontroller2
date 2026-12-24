// IRuntimeLoadDiagnostics: how much the process delays timers and thread-pool work (reported by the advertising_shaper tool).
using System;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// Measures how late the runtime of the process runs work: a dedicated thread (not the pool) and a thread-pool work item are
/// timed continuously, so a stall can be attributed to the operating system, to a starved thread pool or to neither.
/// A platform registers an implementation if it wants the numbers; others simply report nothing.
/// </summary>
public interface IRuntimeLoadDiagnostics
{
    /// <summary>
    /// The longest values since start or the last reset.
    /// </summary>
    RuntimeLoadSnapshot GetSnapshot();

    /// <summary>
    /// Sets the longest values back to zero.
    /// </summary>
    void Reset();
}

/// <summary>
/// Longest values of a measuring period.
/// </summary>
/// <param name="PoolQueueLatencyMs">Longest time a work item waited in the thread-pool queue before a thread ran it.</param>
/// <param name="PoolQueueLatencyAt">When that happened.</param>
/// <param name="ThreadSleepLatenessMs">Longest lateness of a sleeping dedicated thread (operating system scheduling, not the pool).</param>
/// <param name="ThreadSleepLatenessAt">When that happened.</param>
/// <param name="TimerLatenessMs">Longest lateness of a Task.Delay continuation (timer thread plus pool).</param>
/// <param name="TimerLatenessAt">When that happened.</param>
/// <param name="MaxPendingWorkItems">Largest number of queued, not yet started pool work items.</param>
/// <param name="MaxThreads">Largest number of pool threads.</param>
/// <param name="ThreadsNow">Pool threads at this moment.</param>
/// <param name="PendingNow">Queued work items at this moment.</param>
/// <param name="MinWorkerThreads">Configured minimum of pool threads (threads created without delay).</param>
/// <param name="StallsOver300Ms">Number of times the pool queue latency or the timer lateness exceeded 300 ms.</param>
/// <param name="StallsWithBusyPool">Of these, the stalls whose probe was queued while other work items were already waiting (a backlog: starvation).</param>
public sealed record RuntimeLoadSnapshot(
    double PoolQueueLatencyMs,
    DateTimeOffset? PoolQueueLatencyAt,
    double ThreadSleepLatenessMs,
    DateTimeOffset? ThreadSleepLatenessAt,
    double TimerLatenessMs,
    DateTimeOffset? TimerLatenessAt,
    long MaxPendingWorkItems,
    int MaxThreads,
    int ThreadsNow,
    long PendingNow,
    int MinWorkerThreads,
    long StallsOver300Ms,
    long StallsWithBusyPool);
