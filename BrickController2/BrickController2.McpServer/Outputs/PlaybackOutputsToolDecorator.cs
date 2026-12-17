// Decorator of the get_outputs tool: adds the real channel values of the playback (core output observer hook).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Outputs;

/// <summary>
/// Wraps the <c>get_outputs</c> tool of the MCP block. The inner tool reports the values set through MCP and the last
/// telegram; this decorator additionally merges the last values the playback applied to every channel
/// (<see cref="DeviceOutputObservers.GetLastValues"/>) into <c>channels</c>. A playback value wins; when the value set
/// through MCP differs (e.g. after <c>stop_all</c>, which bypasses the playback) it is shown as <c>mcpValue</c>.
/// </summary>
public sealed class PlaybackOutputsToolDecorator : IMcpTool
{
    private readonly IMcpTool _inner;
    private readonly IDeviceManager _deviceManager;

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    /// <param name="inner">The decorated <c>get_outputs</c> tool.</param>
    /// <param name="deviceManager">Used to find the <see cref="Device"/> of a reported device id.</param>
    public PlaybackOutputsToolDecorator(IMcpTool inner, IDeviceManager deviceManager)
    {
        _inner = inner;
        _deviceManager = deviceManager;
    }

    /// <inheritdoc />
    public string Name => _inner.Name;

    /// <inheritdoc />
    public string Description =>
        _inner.Description
        + " Per channel the last value of the playback of creations, controller input and sequences is reported (source=playback; "
        + "if a value set through MCP differs it is added as mcpValue). Values set by the manual test sliders in the app are NOT included "
        + "(they do not pass the playback hook). Empty until the first playback value after the server was enabled.";

    /// <inheritdoc />
    public bool IsReadOnly => _inner.IsReadOnly;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => _inner.CreateInputSchema();

    /// <inheritdoc />
    public async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var result = await _inner.ExecuteAsync(arguments, cancellationToken).ConfigureAwait(false);
        var devices = ToolJson.Snapshot(_deviceManager.Devices);

        foreach (var entry in result["devices"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var id = entry["deviceId"]?.GetValue<string>();
            var device = devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
            if (device is null)
            {
                continue;
            }

            var playback = DeviceOutputObservers.GetLastValues(device);
            if (playback.Count > 0)
            {
                entry["channels"] = Merge(entry["channels"]?.AsArray(), playback);
            }
        }

        return result;
    }

    /// <summary>
    /// Reads a JSON number of any numeric type; false when the node is missing, null or not a number.
    /// </summary>
    private static bool TryReadNumber(JsonNode? node, out double value)
    {
        value = 0;
        // the inner tool stores float / int, parsed JSON stores double: accept whichever the node holds
        if (node is not JsonValue json)
        {
            return false;
        }
        if (json.TryGetValue(out float single))
        {
            value = single;
            return true;
        }
        if (json.TryGetValue(out int whole))
        {
            value = whole;
            return true;
        }
        return json.TryGetValue(out value);
    }

    /// <summary>
    /// Merges the MCP channel entries with the playback values (sorted by channel).
    /// </summary>
    /// <param name="mcpChannels">Entries of the inner tool (<c>source=mcp</c>), may be null.</param>
    /// <param name="playback">Last playback value per channel.</param>
    private static JsonArray Merge(JsonArray? mcpChannels, IReadOnlyDictionary<int, float> playback)
    {
        // channel -> value set through MCP
        // entries without a numeric channel or value are ignored instead of failing the whole tool call
        var mcp = new Dictionary<int, float>();
        foreach (var entry in (mcpChannels ?? []).OfType<JsonObject>())
        {
            if (TryReadNumber(entry["channel"], out var channel) && TryReadNumber(entry["value"], out var mcpValue))
            {
                mcp[(int)channel] = (float)mcpValue;
            }
        }

        var merged = new JsonArray();
        foreach (var channel in mcp.Keys.Union(playback.Keys).OrderBy(c => c))
        {
            if (playback.TryGetValue(channel, out var value))
            {
                var item = new JsonObject { ["channel"] = channel, ["value"] = value, ["source"] = "playback" };
                if (mcp.TryGetValue(channel, out var mcpValue) && mcpValue != value)
                {
                    item["mcpValue"] = mcpValue;
                }
                merged.Add(item);
            }
            else
            {
                merged.Add(new JsonObject { ["channel"] = channel, ["value"] = mcp[channel], ["source"] = "mcp" });
            }
        }

        return merged;
    }
}
