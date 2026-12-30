// Contract of one MCP tool plus the exceptions tools use to report problems.
using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.McpServer.Protocol;

/// <summary>
/// Thrown by a tool when the arguments are invalid; becomes a JSON-RPC error -32602.
/// </summary>
public sealed class McpArgumentException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="message">What is wrong with the arguments.</param>
    public McpArgumentException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown by a tool when the call itself failed (e.g. unknown device); becomes a tool result with <c>isError: true</c>.
/// </summary>
public sealed class McpToolException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="message">Error text shown to the client.</param>
    public McpToolException(string message) : base(message)
    {
    }
}

/// <summary>
/// One tool offered by the server. Implementations are protocol-neutral so the protocol layer can be replaced.
/// </summary>
public interface IMcpTool
{
    /// <summary>
    /// Tool name (snake_case).
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Description shown to the model.
    /// </summary>
    string Description { get; }

    /// <summary>
    /// True when the tool changes nothing (reported to the client as <c>readOnlyHint</c>).
    /// </summary>
    bool IsReadOnly { get; }

    /// <summary>
    /// Whether calls are written to the trace buffer. Polling tools turn this off, otherwise every poll would
    /// add an entry that the next poll returns.
    /// </summary>
    bool IsAudited => true;

    /// <summary>
    /// Creates the JSON schema of the arguments (a new object per call, JSON nodes cannot be shared).
    /// </summary>
    JsonObject CreateInputSchema();

    /// <summary>
    /// Runs the tool.
    /// </summary>
    /// <param name="arguments">The call arguments (never null).</param>
    /// <param name="cancellationToken">Cancelled when the client disconnects or the request times out.</param>
    /// <returns>The structured result.</returns>
    Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken);
}
