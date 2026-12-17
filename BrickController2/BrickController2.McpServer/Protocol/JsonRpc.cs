// JSON-RPC 2.0 helpers: error codes and builders for response messages.
using System.Text.Json.Nodes;

namespace BrickController2.McpServer.Protocol;

/// <summary>
/// Standard JSON-RPC 2.0 error codes.
/// </summary>
public static class JsonRpcErrors
{
    /// <summary>
    /// Invalid JSON was received.
    /// </summary>
    public const int ParseError = -32700;

    /// <summary>
    /// The JSON is not a valid request object.
    /// </summary>
    public const int InvalidRequest = -32600;

    /// <summary>
    /// The method does not exist.
    /// </summary>
    public const int MethodNotFound = -32601;

    /// <summary>
    /// Invalid method parameters.
    /// </summary>
    public const int InvalidParams = -32602;

    /// <summary>
    /// Internal error.
    /// </summary>
    public const int InternalError = -32603;
}

/// <summary>
/// Builders for JSON-RPC response messages.
/// </summary>
public static class JsonRpc
{
    /// <summary>
    /// Builds a success response.
    /// </summary>
    /// <param name="id">The request id (copied).</param>
    /// <param name="result">The result object (taken over, must not have a parent).</param>
    public static JsonObject Result(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result,
    };

    /// <summary>
    /// Builds an error response.
    /// </summary>
    /// <param name="id">The request id (copied), or null if it could not be determined.</param>
    /// <param name="code">One of <see cref="JsonRpcErrors"/>.</param>
    /// <param name="message">Human readable error text.</param>
    public static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };
}
