// Tool get_outputs: output values set through MCP plus the last telegram per device.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Shows what is known about the outputs. Devices have no read-back of their channel values, so stage 1 reports
/// the values that were set through MCP and the last sent telegram (which contains the current output state).
/// </summary>
public sealed class GetOutputsTool : IMcpTool
{
    private readonly IDeviceManager _deviceManager;
    private readonly BleTrafficBuffer _ble;
    private readonly OutputTracker _outputs;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public GetOutputsTool(IDeviceManager deviceManager, BleTrafficBuffer ble, OutputTracker outputs)
    {
        _deviceManager = deviceManager;
        _ble = ble;
        _outputs = outputs;
    }

    /// <inheritdoc />
    public string Name => "get_outputs";

    /// <inheritdoc />
    public string Description =>
        "Output state of the devices with output channels: values set through MCP (source=mcp) and the last sent telegram as hex. "
        + "Values set by the app itself are only visible inside that telegram.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object([], ("deviceId", Schema.String("Only this device (default: all devices with outputs).")));

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var deviceId = arguments.GetString("deviceId");
        var devices = ToolJson.Snapshot(_deviceManager.Devices).Where(d => d.HasOutputChannel);
        if (!string.IsNullOrEmpty(deviceId))
        {
            devices = devices.Where(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (!devices.Any())
            {
                throw new McpToolException($"Unknown device id or device without outputs: {deviceId}");
            }
        }

        var result = new JsonArray();
        foreach (var device in devices)
        {
            var channels = new JsonArray(_outputs.Get(device.Id)
                .Select(c => (JsonNode)new JsonObject { ["channel"] = c.Channel, ["value"] = c.Value, ["source"] = "mcp" }).ToArray());
            var last = _ble.GetDeviceTraffic(device.Address)?.LastTx;
            result.Add(new JsonObject
            {
                ["deviceId"] = device.Id,
                ["channels"] = channels,
                ["lastTelegram"] = last is null ? null : new JsonObject { ["ts"] = ToolJson.Timestamp(last.Timestamp), ["hex"] = ToolJson.Hex(last.Data) },
            });
        }

        return Task.FromResult(new JsonObject { ["devices"] = result });
    }
}
