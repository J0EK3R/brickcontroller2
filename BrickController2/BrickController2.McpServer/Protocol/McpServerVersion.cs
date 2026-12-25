// Single place of the manually maintained version of the MCP tool interface.
namespace BrickController2.McpServer.Protocol;

/// <summary>
/// Version of the MCP tool interface (tools, arguments, result fields), reported as <c>serverInfo.version</c>
/// and as <c>app_info.mcp.serverVersion</c>. It is maintained by hand: every change to MCP tools (any mcp* block)
/// bumps it in the same commit. See the section "Versioning" of the McpServer README.
/// </summary>
public static class McpServerVersion
{
    /// <summary>
    /// Semantic version: MAJOR = breaking tool change, MINOR = new tool/argument/result field, PATCH = behaviour fix.
    /// </summary>
    public const string Current = "1.10.1";
}
