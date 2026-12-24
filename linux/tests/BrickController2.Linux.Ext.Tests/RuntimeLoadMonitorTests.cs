// Tests of the runtime load monitor (thread pool and timer measurements for the advertising_shaper tool).
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.Ext.Mcp;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// The monitor measures continuously from its own thread and can be reset.
/// </summary>
public class RuntimeLoadMonitorTests
{
    [Fact]
    public async Task ItSamplesThePoolAndTheTimerAndResetsTheLongestValues()
    {
        using var monitor = new RuntimeLoadMonitor(NullLogger<RuntimeLoadMonitor>.Instance);
        await Task.Delay(600);

        var snapshot = monitor.GetSnapshot();
        snapshot.PoolQueueLatencyAt.Should().NotBeNull("a probe has run through the pool");
        snapshot.ThreadSleepLatenessAt.Should().NotBeNull("the sampler thread has slept");
        snapshot.MaxThreads.Should().BeGreaterThan(0);
        snapshot.MinWorkerThreads.Should().BeGreaterThan(0);

        monitor.Reset();
        monitor.GetSnapshot().PoolQueueLatencyAt.Should().BeNull();
        monitor.GetSnapshot().StallsOver300Ms.Should().Be(0);
    }

    [Fact]
    public async Task BlockedPoolThreadsShowAsAPoolQueueLatencyAndStall()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(2, io); // few threads, so a handful of blocked ones starve the pool
        try
        {
            using var monitor = new RuntimeLoadMonitor(NullLogger<RuntimeLoadMonitor>.Instance);
            await Task.Delay(200);
            monitor.Reset();
            for (var i = 0; i < 40; i++)
            {
                _ = Task.Run(() => Thread.Sleep(1500)); // like a blocking socket read
            }

            await Task.Delay(2500);

            var snapshot = monitor.GetSnapshot();
            snapshot.PoolQueueLatencyMs.Should().BeGreaterThan(300, "the probe waited for a free pool thread");
            snapshot.StallsOver300Ms.Should().BeGreaterThan(0);
        }
        finally
        {
            ThreadPool.SetMinThreads(workers, io);
        }
    }
}

/// <summary>
/// The Swan console filter keeps warnings and drops the per request information lines.
/// </summary>
public class SwanConsoleFilterTests
{
    [Fact]
    public void InstallingTwiceIsHarmlessAndTheFilterOnlyAcceptsWarnings()
    {
        BrickController2.Linux.Ext.Mcp.SwanConsoleFilter.Install();
        BrickController2.Linux.Ext.Mcp.SwanConsoleFilter.Install();

        new BrickController2.Linux.Ext.Mcp.SwanConsoleFilter().LogLevel.Should().Be(Swan.Logging.LogLevel.Warning);
    }
}
