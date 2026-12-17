// Builders for the result object of tools/call.
using System.Text.Json.Nodes;

namespace BrickController2.McpServer.Protocol;

/// <summary>
/// Creates MCP <c>tools/call</c> result objects.
/// </summary>
public static class McpToolResult
{
    /// <summary>
    /// Success result: the structured content serialized as text (for clients that ignore structuredContent) plus the content itself.
    /// </summary>
    /// <param name="structured">The result data (taken over).</param>
    public static JsonObject Success(JsonObject structured) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString() }),
        ["structuredContent"] = structured,
        ["isError"] = false,
    };

    /// <summary>
    /// Error result: the call was understood but failed.
    /// </summary>
    /// <param name="message">Error text.</param>
    public static JsonObject Error(string message) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
        ["isError"] = true,
    };
}
