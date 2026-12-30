// One line of the in-app trace buffer.
using System;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// One entry of the trace buffer.
/// </summary>
/// <param name="Timestamp">UTC time the entry was captured.</param>
/// <param name="Level">Severity.</param>
/// <param name="Source">Origin of the entry (e.g. "log", "debug", "device", "mcp", or an ILogger category).</param>
/// <param name="Message">The message text.</param>
public sealed record TraceEntry(DateTimeOffset Timestamp, LogLevel Level, string Source, string Message);
