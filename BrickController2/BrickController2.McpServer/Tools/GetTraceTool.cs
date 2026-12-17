// Tool get_trace: cursor based read of the trace buffer.
using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Protocol;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Reads trace entries; poll with <c>since = nextCursor</c> to receive only new entries.
/// </summary>
public sealed class GetTraceTool : IMcpTool
{
    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="trace">The buffer to read.</param>
    public GetTraceTool(TraceBuffer trace)
    {
        _trace = trace;
    }

    /// <inheritdoc />
    public string Name => "get_trace";

    /// <inheritdoc />
    public string Description =>
        "Reads the in-app trace (log output, device events, errors). Returns entries and nextCursor; call again with since=nextCursor to poll. 'dropped' counts entries lost because the buffer wrapped.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    // Reading the trace must not create new trace lines, otherwise every poll would find its own audit line.
    /// <inheritdoc />
    public bool IsAudited => false;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object(
        [],
        ("since", Schema.Integer("Cursor: first sequence number wanted; 0 = oldest available.", 0)),
        ("max", Schema.Integer("Maximum number of entries (default 200).", 1, 500)),
        ("minLevel", Schema.String("Minimum level (default debug).", "debug", "info", "warn", "error")),
        ("source", Schema.String("Only entries whose source starts with this text.")),
        ("contains", Schema.String("Only entries whose message contains this text (case-insensitive).")));

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var since = arguments.GetInt("since", 0, 0);
        var max = (int)arguments.GetInt("max", 200, 1, 500);
        var minLevel = arguments.GetChoice("minLevel", "debug", "debug", "info", "warn", "error") switch
        {
            "info" => LogLevel.Information,
            "warn" => LogLevel.Warning,
            "error" => LogLevel.Error,
            _ => LogLevel.Trace,
        };
        var source = arguments.GetString("source");
        var contains = arguments.GetString("contains");

        var result = _trace.Entries.ReadSince(since, max, e =>
            e.Level >= minLevel
            && (string.IsNullOrEmpty(source) || e.Source.StartsWith(source, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(contains) || e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)));

        return Task.FromResult(ToolJson.Page(result, ToolJson.Describe));
    }
}
