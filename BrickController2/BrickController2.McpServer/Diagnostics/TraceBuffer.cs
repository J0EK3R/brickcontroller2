// Bounded in-memory trace of the app (log output, device events, MCP audit lines).
using System;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// The trace buffer. Everything that wants to appear in <c>get_trace</c> calls <see cref="Add"/>.
/// Adding never throws and does nothing while capturing is disabled.
/// </summary>
public sealed class TraceBuffer
{
    private readonly McpRuntimeState _state;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the buffer.
    /// </summary>
    /// <param name="state">Runtime state holding the capture switch.</param>
    /// <param name="time">Clock for the entry timestamps.</param>
    /// <param name="capacity">Maximum number of entries.</param>
    public TraceBuffer(McpRuntimeState state, TimeProvider time, int capacity = 2000)
    {
        _state = state;
        _time = time;
        Entries = new RingBuffer<TraceEntry>(capacity);
    }

    /// <summary>
    /// The underlying ring buffer (read access for the tools).
    /// </summary>
    public RingBuffer<TraceEntry> Entries { get; }

    /// <summary>
    /// Whether entries are currently recorded; callers can skip building messages when false.
    /// </summary>
    public bool IsCapturing => _state.CaptureEnabled;

    /// <summary>
    /// Adds an entry (ignored while capturing is disabled).
    /// </summary>
    /// <param name="level">Severity.</param>
    /// <param name="source">Origin of the entry.</param>
    /// <param name="message">The message text.</param>
    public void Add(LogLevel level, string source, string message)
    {
        if (!_state.CaptureEnabled)
        {
            return;
        }

        try
        {
            Entries.Append(new TraceEntry(_time.GetUtcNow(), level, source, message));
        }
        catch
        {
            // Capturing must never throw into the code that is being observed.
        }
    }
}
