using BrickController2.Helpers;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using Xunit;

namespace BrickController2.Tests.Helpers;

/// <summary>
/// Tests of the sink registration of <see cref="Log"/>.
/// <see cref="Log"/> is static and shared by parallel tests, so every test filters by its own unique marker.
/// </summary>
public class LogTests
{
    private sealed class RecordingSink : ILogSink
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public void Write(LogLevel level, string message, Exception? exception) => Entries.Enqueue((level, message, exception));
    }

    private sealed class ThrowingSink : ILogSink
    {
        public void Write(LogLevel level, string message, Exception? exception) => throw new InvalidOperationException("sink failure");
    }

    [Fact]
    public void Debug_ForwardsMessageToRegisteredSink()
    {
        var sink = new RecordingSink();
        using var registration = Log.AddSink(sink);

        Log.Debug("marker-debug");

        sink.Entries.Should().ContainSingle(e => e.Message == "marker-debug" && e.Level == LogLevel.Debug && e.Exception == null);
    }

    [Fact]
    public void Error_ForwardsMessageAndExceptionToRegisteredSink()
    {
        var sink = new RecordingSink();
        using var registration = Log.AddSink(sink);
        var exception = new InvalidOperationException("boom");

        Log.Error("marker-error", exception);

        sink.Entries.Should().ContainSingle(e => e.Message == "marker-error" && e.Level == LogLevel.Error && e.Exception == exception);
    }

    [Fact]
    public void Dispose_RemovesSink()
    {
        var sink = new RecordingSink();
        var registration = Log.AddSink(sink);
        registration.Dispose();
        registration.Dispose(); // second dispose must be harmless

        Log.Debug("marker-after-dispose");

        sink.Entries.Should().BeEmpty();
    }

    [Fact]
    public void FailingSink_DoesNotAffectCallerOrOtherSinks()
    {
        var recording = new RecordingSink();
        using var failing = Log.AddSink(new ThrowingSink());
        using var good = Log.AddSink(recording);

        var act = () => Log.Debug("marker-failing");

        act.Should().NotThrow();
        recording.Entries.Should().ContainSingle(e => e.Message == "marker-failing");
    }

    [Fact]
    public void AddSink_Null_Throws()
    {
        var act = () => Log.AddSink(null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
