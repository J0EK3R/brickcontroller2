// Captures System.Diagnostics.Debug/Trace output (Debug.WriteLine exists in DEBUG builds only).
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// <see cref="TraceListener"/> that copies <c>Debug.WriteLine</c> / <c>Trace.WriteLine</c> output into the trace buffer.
/// In Release builds the compiler removes <c>Debug.*</c> calls, so only <c>Trace.*</c> output and
/// <see cref="BrickController2.Helpers.Log"/> messages arrive there.
/// </summary>
public sealed class DebugTraceListener : TraceListener
{
    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the listener.
    /// </summary>
    /// <param name="trace">Target buffer.</param>
    public DebugTraceListener(TraceBuffer trace)
    {
        _trace = trace;
    }

    /// <inheritdoc />
    public override void Write(string? message)
    {
        // Partial writes (without line end) are rare; record them as complete lines too.
        WriteLine(message);
    }

    /// <inheritdoc />
    public override void WriteLine(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            _trace.Add(LogLevel.Debug, "debug", message.TrimEnd());
        }
    }
}
