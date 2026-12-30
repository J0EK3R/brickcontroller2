// Collection of the tools offered by the server.
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.McpServer.Protocol;

/// <summary>
/// Looks up tools by name and lists them in a stable order.
/// </summary>
public sealed class McpToolRegistry
{
    private readonly Dictionary<string, IMcpTool> _tools;

    /// <summary>
    /// Creates the registry (the container injects all registered tools).
    /// </summary>
    /// <param name="tools">The tools to offer; names must be unique.</param>
    public McpToolRegistry(IEnumerable<IMcpTool> tools)
    {
        _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// All tools ordered by name.
    /// </summary>
    public IReadOnlyList<IMcpTool> Tools => _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Finds a tool by exact name.
    /// </summary>
    /// <param name="name">Tool name.</param>
    /// <returns>The tool or null.</returns>
    public IMcpTool? Find(string name) => _tools.GetValueOrDefault(name);
}
