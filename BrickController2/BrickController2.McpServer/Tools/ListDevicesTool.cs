// Tool list_devices: all devices known to the app with their state.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Lists the devices of the app (connected or not).
/// </summary>
public sealed class ListDevicesTool : IMcpTool
{
    private readonly IDeviceManager _deviceManager;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="deviceManager">Source of the devices.</param>
    public ListDevicesTool(IDeviceManager deviceManager)
    {
        _deviceManager = deviceManager;
    }

    /// <inheritdoc />
    public string Name => "list_devices";

    /// <inheritdoc />
    public string Description => "Lists all devices known to the app: id, name, type, address, connection state, firmware, battery, channels.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object([]);

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var devices = new JsonArray(ToolJson.Snapshot(_deviceManager.Devices).Select(d => (JsonNode)ToolJson.Describe(d)).ToArray());
        return Task.FromResult(new JsonObject { ["devices"] = devices });
    }
}
