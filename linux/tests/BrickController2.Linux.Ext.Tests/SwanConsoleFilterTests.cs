// SwanConsoleFilterTests: the request lines of EmbedIO (Swan, level Info) are off by default, warnings and errors stay, BC2_MCP_REQUEST_LOG=on keeps them.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using BrickController2.Linux.Ext.Mcp;
using FluentAssertions;
using Swan.Logging;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// Tests of <see cref="SwanConsoleFilter"/>. Swan logging is global static state: the tests that touch the real Swan pipeline
/// register their own filter instance with a capturing sink and remove it again; they never call <c>Install</c>.
/// </summary>
[Collection("SwanLogging")]
public sealed class SwanConsoleFilterTests
{
    private static LogMessageReceivedEventArgs Message(LogLevel level) =>
        new(1, level, DateTime.UtcNow, "test", level + " message", null, "member", "file", 1);

    /// <summary>
    /// Only Warning, Error and Fatal pass, the Info request lines and below are dropped.
    /// </summary>
    [Theory]
    [InlineData(LogLevel.Trace, false)]
    [InlineData(LogLevel.Debug, false)]
    [InlineData(LogLevel.Info, false)]
    [InlineData(LogLevel.Warning, true)]
    [InlineData(LogLevel.Error, true)]
    [InlineData(LogLevel.Fatal, true)]
    public void Log_ForwardsOnlyWarningsAndAbove(LogLevel level, bool forwarded)
    {
        var received = new ConcurrentQueue<LogMessageReceivedEventArgs>();
        using var filter = new SwanConsoleFilter(received.Enqueue);

        filter.Log(Message(level));

        (received.Count == 1).Should().Be(forwarded);
    }

    /// <summary>
    /// Through the real Swan pipeline: an Info line is swallowed, a warning and an error arrive.
    /// </summary>
    [Fact]
    public void SwanPipeline_DropsInfoButKeepsWarningsAndErrors()
    {
        var received = new ConcurrentQueue<LogMessageReceivedEventArgs>();
        var filter = new SwanConsoleFilter(received.Enqueue);
        Logger.RegisterLogger(filter);
        try
        {
            Logger.Info("request line", nameof(SwanConsoleFilterTests));
            Logger.Warn("a warning", nameof(SwanConsoleFilterTests));
            Logger.Error("an error", nameof(SwanConsoleFilterTests));

            // Swan delivers asynchronously: wait until both arrived (or give up after 5 s)
            SpinWait.SpinUntil(() => received.Count >= 2, TimeSpan.FromSeconds(5));
            Thread.Sleep(200); // a wrongly forwarded Info line would show up now

            received.Select(m => m.Message).Should().BeEquivalentTo("a warning", "an error");
        }
        finally
        {
            Logger.UnregisterLogger(filter);
        }
    }

    /// <summary>
    /// <c>on</c> (any case) keeps the request lines: nothing is installed.
    /// </summary>
    [Theory]
    [InlineData("on")]
    [InlineData("ON")]
    public void InstallUnlessRequestLogOn_On_InstallsNothing(string value)
    {
        SwanConsoleFilter.InstallUnlessRequestLogOn(value).Should().BeFalse();
    }

    /// <summary>
    /// Unset, empty or any other value means the default: the filter is active.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("off")]
    public void InstallUnlessRequestLogOn_DefaultInstallsFilter(string? value)
    {
        SwanConsoleFilter.InstallUnlessRequestLogOn(value).Should().BeTrue();
    }
}
