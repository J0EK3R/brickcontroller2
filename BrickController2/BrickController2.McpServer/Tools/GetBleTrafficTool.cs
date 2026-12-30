// Tool get_ble_traffic: cursor based read of the captured BLE telegrams.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Reads the raw BLE traffic (GATT writes/reads/notifications, advertising, connect/disconnect, scan results).
/// </summary>
public sealed class GetBleTrafficTool : IMcpTool
{
    private static readonly string[] KindNames = Enum.GetValues<BleKind>().Select(BleKinds.Name).ToArray();

    private readonly BleTrafficBuffer _ble;
    private readonly IDeviceManager _deviceManager;
    private readonly TransmitterCheck _transmitter;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="ble">The buffer to read.</param>
    /// <param name="deviceManager">Resolves device ids and addresses.</param>
    /// <param name="transmitter">Tells whether Bluetooth is known to be unusable.</param>
    public GetBleTrafficTool(BleTrafficBuffer ble, IDeviceManager deviceManager, TransmitterCheck transmitter)
    {
        _ble = ble;
        _deviceManager = deviceManager;
        _transmitter = transmitter;
    }

    /// <inheritdoc />
    public string Name => "get_ble_traffic";

    /// <inheritdoc />
    public string Description =>
        "Reads captured raw BLE traffic as hex (tx = app to device, rx = device to app). Poll with since=nextCursor. "
        + "Advertiser telegrams (e.g. MouldKing, CaDA) have no device id. Capture runs only while the MCP server is enabled. "
        + "The answer carries 'warnings' when Bluetooth is off or not available: the entries are then recorded but may not have left the device.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    // See GetTraceTool: polling tools are not audited.
    /// <inheritdoc />
    public bool IsAudited => false;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object(
        [],
        ("since", Schema.Integer("Cursor: first sequence number wanted; 0 = oldest available.", 0)),
        ("max", Schema.Integer("Maximum number of entries (default 200).", 1, 500)),
        ("deviceId", Schema.String("Only traffic of this device (id from list_devices).")),
        ("direction", Schema.String("tx (app to device), rx (device to app) or any (default).", "tx", "rx", "any")),
        ("kind", Schema.String("Only this kind of entry.", KindNames)));

    /// <inheritdoc />
    public async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var since = arguments.GetInt("since", 0, 0);
        var max = (int)arguments.GetInt("max", 200, 1, 500);
        var direction = arguments.GetChoice("direction", "any", "tx", "rx", "any");
        var kind = arguments.GetChoice("kind", string.Empty, KindNames);
        var devices = ToolJson.Snapshot(_deviceManager.Devices);

        string? address = null;
        if (arguments.GetString("deviceId") is { Length: > 0 } deviceId)
        {
            address = devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase))?.Address
                ?? throw new McpToolException($"Unknown device id: {deviceId}");
        }

        var result = _ble.Entries.ReadSince(since, max, e =>
            (address is null || string.Equals(e.Address, address, StringComparison.OrdinalIgnoreCase))
            && (direction == "any" || BleKinds.Name(e.Direction) == direction)
            && (kind.Length == 0 || BleKinds.Name(e.Kind) == kind));

        var ids = devices.GroupBy(d => d.Address, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var page = ToolJson.Page(result, e => ToolJson.Describe(e, ids));
        if (await _transmitter.GetWarningAsync() is { } warning)
        {
            page["warnings"] = new JsonArray(warning);
        }

        return page;
    }
}
