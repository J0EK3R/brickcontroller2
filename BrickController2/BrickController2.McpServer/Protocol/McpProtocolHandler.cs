// Minimal MCP server protocol: initialize, ping, tools/list, tools/call over JSON-RPC 2.0 (no transport code).
using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Diagnostics;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Protocol;

/// <summary>
/// Outcome of one JSON-RPC message.
/// </summary>
/// <param name="StatusCode">HTTP status to answer with (200 with body, 202 without).</param>
/// <param name="Body">Serialized JSON-RPC response, or null for notifications.</param>
/// <param name="SessionId">Session id to return in the <c>Mcp-Session-Id</c> header (only for initialize).</param>
public sealed record McpReply(int StatusCode, string? Body, string? SessionId = null);

/// <summary>
/// Handles one JSON-RPC message of the Streamable HTTP transport. Stateless: the session id is handed out
/// but never required, so a restarted client just works.
/// </summary>
public sealed class McpProtocolHandler
{
    /// <summary>
    /// Protocol versions the server speaks, newest first.
    /// </summary>
    public static readonly string[] SupportedVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    private const string Instructions =
        "Diagnostics of the BrickController2 app. Use app_info first, list_devices / get_device for the devices, "
        + "get_trace and get_ble_traffic with the returned nextCursor as 'since' to poll, stop_all to stop all motors.";

    private readonly McpToolRegistry _tools;
    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the handler.
    /// </summary>
    /// <param name="tools">The offered tools.</param>
    /// <param name="trace">Buffer that receives one audit line per tool call.</param>
    public McpProtocolHandler(McpToolRegistry tools, TraceBuffer trace)
    {
        _tools = tools;
        _trace = trace;
    }

    /// <summary>
    /// Version string reported in <c>serverInfo</c>.
    /// </summary>
    public static string ServerVersion { get; } = typeof(McpProtocolHandler).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>
    /// Processes one request body.
    /// </summary>
    /// <param name="body">The raw HTTP body.</param>
    /// <param name="cancellationToken">Cancelled when the request is aborted.</param>
    public async Task<McpReply> HandleAsync(string body, CancellationToken cancellationToken)
    {
        JsonNode? message;
        try
        {
            message = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return Reply(JsonRpc.Error(null, JsonRpcErrors.ParseError, "Parse error"));
        }

        // Batches were removed from the protocol in 2025-06-18; anything but a single object is invalid.
        if (message is not JsonObject request)
        {
            return Reply(JsonRpc.Error(null, JsonRpcErrors.InvalidRequest, "Expected a single JSON-RPC request object"));
        }

        var id = request["id"];
        if (request["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method))
        {
            // Responses of the client (to server requests) carry no method; we send none, so just acknowledge.
            return request.ContainsKey("result") || request.ContainsKey("error")
                ? new McpReply(202, null)
                : Reply(JsonRpc.Error(id, JsonRpcErrors.InvalidRequest, "Missing method"));
        }

        if (id is null)
        {
            // Notification (e.g. notifications/initialized): nothing to answer.
            return new McpReply(202, null);
        }

        try
        {
            return method switch
            {
                "initialize" => Initialize(id, request["params"] as JsonObject),
                "ping" => Reply(JsonRpc.Result(id, new JsonObject())),
                "tools/list" => Reply(JsonRpc.Result(id, ListTools())),
                "tools/call" => await CallToolAsync(id, request["params"] as JsonObject, cancellationToken),
                _ => Reply(JsonRpc.Error(id, JsonRpcErrors.MethodNotFound, $"Method not found: {method}")),
            };
        }
        catch (McpArgumentException ex)
        {
            return Reply(JsonRpc.Error(id, JsonRpcErrors.InvalidParams, ex.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Reply(JsonRpc.Error(id, JsonRpcErrors.InternalError, "Internal error: " + ex.Message));
        }
    }

    private static McpReply Reply(JsonObject response) => new(200, response.ToJsonString());

    private static McpReply Initialize(JsonNode id, JsonObject? parameters)
    {
        // Answer with the client's version when we speak it, otherwise with our newest one.
        var requested = (parameters?["protocolVersion"] as JsonValue)?.TryGetValue<string>(out var v) == true ? v : null;
        var version = requested is not null && SupportedVersions.Contains(requested) ? requested : SupportedVersions[0];

        var result = new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "brickcontroller2", ["version"] = ServerVersion },
            ["instructions"] = Instructions,
        };
        return new McpReply(200, JsonRpc.Result(id, result).ToJsonString(), Guid.NewGuid().ToString("N"));
    }

    private JsonObject ListTools()
    {
        var tools = new JsonArray();
        foreach (var tool in _tools.Tools)
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.CreateInputSchema(),
                ["annotations"] = new JsonObject { ["readOnlyHint"] = tool.IsReadOnly },
            });
        }

        return new JsonObject { ["tools"] = tools };
    }

    private async Task<McpReply> CallToolAsync(JsonNode id, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var name = (parameters?["name"] as JsonValue)?.TryGetValue<string>(out var n) == true ? n : null;
        if (string.IsNullOrEmpty(name))
        {
            throw new McpArgumentException("Missing tool name");
        }

        var tool = _tools.Find(name) ?? throw new McpArgumentException($"Unknown tool: {name}");
        var argumentsNode = parameters!["arguments"];
        if (argumentsNode is not null && argumentsNode is not JsonObject)
        {
            throw new McpArgumentException("'arguments' must be an object");
        }

        JsonObject result;
        try
        {
            var structured = await tool.ExecuteAsync(new ToolArguments(argumentsNode as JsonObject), cancellationToken);
            result = McpToolResult.Success(structured);
        }
        catch (McpArgumentException)
        {
            throw;
        }
        catch (McpToolException ex)
        {
            result = McpToolResult.Error(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failing tool must never crash the server: report it as a tool error.
            result = McpToolResult.Error($"{tool.Name} failed: {ex.Message}");
        }

        if (tool.IsAudited)
        {
            var failed = result["isError"]?.GetValue<bool>() == true;
            _trace.Add(failed ? LogLevel.Warning : LogLevel.Debug, "mcp", $"tools/call {tool.Name}{(failed ? " (error)" : string.Empty)}");
        }

        return Reply(JsonRpc.Result(id, result));
    }
}
