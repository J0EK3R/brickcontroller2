// Remembers the output values that were set through MCP (devices have no read-back in the core).
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Last output value per device channel that the MCP server set. Stage 1 only sets 0 (stop_all); real read-back of
/// values set by the app itself needs a core hook.
/// </summary>
public sealed class OutputTracker
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, float>> _values = new();

    /// <summary>
    /// Remembers a value.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="value">Value that was set.</param>
    public void Set(string deviceId, int channel, float value)
        => _values.GetOrAdd(deviceId, _ => new()).AddOrUpdate(channel, value, (_, _) => value);

    /// <summary>
    /// Returns the remembered values of a device ordered by channel.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    public IReadOnlyList<(int Channel, float Value)> Get(string deviceId)
        => _values.TryGetValue(deviceId, out var channels)
            ? channels.OrderBy(c => c.Key).Select(c => (c.Key, c.Value)).ToList()
            : [];
}
