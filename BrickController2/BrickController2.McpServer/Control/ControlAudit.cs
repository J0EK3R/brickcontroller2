// Audit trace of the control features (source "mcp-control").
using BrickController2.McpServer.Diagnostics;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Thin wrapper around the <see cref="TraceBuffer"/> so every control component writes its audit lines with the same
/// source name. Nothing written here may contain secrets (no tokens); raw hex is only traced in shortened form.
/// </summary>
public sealed class ControlAudit
{
    /// <summary>
    /// Source name of all audit lines.
    /// </summary>
    public const string Source = "mcp-control";

    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the audit writer.
    /// </summary>
    /// <param name="trace">Target buffer (adding never throws).</param>
    public ControlAudit(TraceBuffer trace)
    {
        _trace = trace;
    }

    /// <summary>
    /// Writes an informational line.
    /// </summary>
    /// <param name="message">The message text.</param>
    public void Info(string message) => _trace.Add(LogLevel.Information, Source, message);

    /// <summary>
    /// Writes a warning line.
    /// </summary>
    /// <param name="message">The message text.</param>
    public void Warning(string message) => _trace.Add(LogLevel.Warning, Source, message);

    /// <summary>
    /// Writes an error line.
    /// </summary>
    /// <param name="message">The message text.</param>
    public void Error(string message) => _trace.Add(LogLevel.Error, Source, message);
}
