// Tool get_device: one device with its settings and the last BLE telegrams.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Details of one device: everything of <c>list_devices</c> plus settings and traffic summary.
/// </summary>
public sealed class GetDeviceTool : IMcpTool
{
    private readonly IDeviceManager _deviceManager;
    private readonly BleTrafficBuffer _ble;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="deviceManager">Source of the devices.</param>
    /// <param name="ble">Source of the traffic summary.</param>
    public GetDeviceTool(IDeviceManager deviceManager, BleTrafficBuffer ble)
    {
        _deviceManager = deviceManager;
        _ble = ble;
    }

    /// <inheritdoc />
    public string Name => "get_device";

    /// <inheritdoc />
    public string Description => "One device with its settings and the last sent/received BLE telegram (hex) and telegram counters.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object(["id"], ("id", Schema.String("Device id as returned by list_devices.")));

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var id = arguments.GetRequiredString("id");
        var device = ToolJson.Snapshot(_deviceManager.Devices).FirstOrDefault(d => string.Equals(d.Id, id, System.StringComparison.OrdinalIgnoreCase))
            ?? throw new McpToolException($"Unknown device id: {id}");

        var json = ToolJson.Describe(device);
        json["settings"] = new JsonArray(device.CurrentSettings.Select(s => (JsonNode)ToolJson.Describe(s)).ToArray());

        var traffic = _ble.GetDeviceTraffic(device.Address);
        json["lastTx"] = Telegram(traffic?.LastTx);
        json["lastRx"] = Telegram(traffic?.LastRx);
        json["txCount"] = traffic?.TxCount ?? 0;
        json["rxCount"] = traffic?.RxCount ?? 0;
        return Task.FromResult(json);
    }

    private static JsonObject? Telegram(BleTrafficEntry? entry) => entry is null
        ? null
        : new JsonObject
        {
            ["ts"] = ToolJson.Timestamp(entry.Timestamp),
            ["hex"] = ToolJson.Hex(entry.Data),
            ["kind"] = BleKinds.Name(entry.Kind),
        };
}
