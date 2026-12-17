// Tool app_info: app, platform and MCP server status in one call.
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Returns version, platform, Bluetooth state, device count and the state of the MCP server and its buffers.
/// </summary>
public sealed class AppInfoTool : IMcpTool
{
    private readonly IAppEnvironment _environment;
    private readonly IDeviceManager _deviceManager;
    private readonly McpRuntimeState _state;
    private readonly TraceBuffer _trace;
    private readonly BleTrafficBuffer _ble;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public AppInfoTool(IAppEnvironment environment, IDeviceManager deviceManager, McpRuntimeState state, TraceBuffer trace, BleTrafficBuffer ble)
    {
        _environment = environment;
        _deviceManager = deviceManager;
        _state = state;
        _trace = trace;
        _ble = ble;
    }

    /// <inheritdoc />
    public string Name => "app_info";

    /// <inheritdoc />
    public string Description => "App version, platform, Bluetooth state, number of devices and the status of the MCP server and its trace buffers.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object([]);

    /// <inheritdoc />
    public async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        bool? bluetoothOn = null;
        try
        {
            bluetoothOn = await _deviceManager.IsBluetoothOnAsync();
        }
        catch
        {
            // Unknown Bluetooth state is reported as null.
        }

        return new JsonObject
        {
            ["app"] = "BrickController2",
            ["version"] = _environment.Version,
            ["build"] = _environment.Build,
            ["platform"] = _environment.Platform,
            ["osVersion"] = _environment.OsVersion,
            ["deviceModel"] = _environment.DeviceModel,
            ["uptimeSec"] = (long)_environment.Uptime.TotalSeconds,
            ["bluetoothOn"] = bluetoothOn,
            ["isScanning"] = _deviceManager.IsScanning,
            ["deviceCount"] = ToolJson.Snapshot(_deviceManager.Devices).Count,
            ["mcp"] = new JsonObject
            {
                ["protocolVersion"] = McpProtocolHandler.SupportedVersions[0],
                ["serverVersion"] = McpProtocolHandler.ServerVersion,
                ["uptimeSec"] = (long)_state.UptimeSeconds,
                ["requestCount"] = _state.RequestCount,
                ["clientsSeen"] = _state.ClientsSeen,
                ["allowControl"] = false,
                ["allowRaw"] = false,
            },
            ["buffers"] = new JsonObject
            {
                ["trace"] = ToolJson.Describe(_trace.Entries),
                ["ble"] = ToolJson.Describe(_ble.Entries),
            },
        };
    }
}
