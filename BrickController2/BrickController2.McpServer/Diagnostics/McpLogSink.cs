// Forwards the messages written through BrickController2.Helpers.Log to the trace buffer.
using System;
using BrickController2.Helpers;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// <see cref="ILogSink"/> that feeds <see cref="Log"/> output (also in Release builds) into the <see cref="TraceBuffer"/>.
/// </summary>
public sealed class McpLogSink : ILogSink
{
    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the sink.
    /// </summary>
    /// <param name="trace">Target buffer.</param>
    public McpLogSink(TraceBuffer trace)
    {
        _trace = trace;
    }

    /// <inheritdoc />
    public void Write(LogLevel level, string message, Exception? exception)
        => _trace.Add(level, "log", exception is null ? message : $"{message} | {exception}");
}
