// Tool clear_trace: empties the trace buffer.
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Clears the trace buffer; cursors keep increasing so a poller does not see old entries again.
/// </summary>
public sealed class ClearTraceTool : IMcpTool
{
    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="trace">The buffer to clear.</param>
    public ClearTraceTool(TraceBuffer trace)
    {
        _trace = trace;
    }

    /// <inheritdoc />
    public string Name => "clear_trace";

    /// <inheritdoc />
    public string Description => "Clears the trace buffer. Sequence numbers keep increasing.";

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object([]);

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
        => Task.FromResult(new JsonObject { ["cleared"] = _trace.Entries.Clear() });
}
