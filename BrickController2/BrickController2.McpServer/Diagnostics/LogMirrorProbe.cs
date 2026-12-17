// Detects whether Helpers.Log mirrors its messages to Debug.WriteLine (DEBUG build of the core project).
using System;
using System.Diagnostics;
using System.Threading;
using BrickController2.Helpers;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// In DEBUG builds <see cref="Log"/> writes every message to <c>Debug.WriteLine</c> and to its sinks.
/// The <see cref="DebugTraceListener"/> already records the first path, so a <see cref="McpLogSink"/> would record
/// each message a second time. The probe lets the server register the sink only when it is needed (Release builds).
/// </summary>
public static class LogMirrorProbe
{
    private static readonly Lazy<bool> Mirrored = new(Detect, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// True when <see cref="Log"/> output reaches <c>Trace.Listeners</c> (so the debug listener sees it).
    /// </summary>
    public static bool IsLogMirroredToDebugOutput => Mirrored.Value;

    private static bool Detect()
    {
        var probe = new ProbeListener();
        Trace.Listeners.Add(probe);
        try
        {
            Log.Debug("mcp-log-mirror-probe");
        }
        finally
        {
            Trace.Listeners.Remove(probe);
        }

        return probe.Seen;
    }

    /// <summary>
    /// Listener that remembers whether the probe message arrived.
    /// </summary>
    private sealed class ProbeListener : TraceListener
    {
        public bool Seen { get; private set; }

        public override void Write(string? message) => WriteLine(message);

        public override void WriteLine(string? message)
        {
            if (message is not null && message.Contains("mcp-log-mirror-probe"))
            {
                Seen = true;
            }
        }
    }
}
