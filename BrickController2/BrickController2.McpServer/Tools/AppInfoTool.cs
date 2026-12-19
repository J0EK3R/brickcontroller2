// Tool app_info: app, platform and MCP server status in one call.
using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Protocol;
using BrickController2.UI.Services.AppIdentifier;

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
    private readonly Lazy<IAppIdentifierService> _appIdentifier;

    /// <summary>
    /// Number of identifier bytes requested from the service. This is the service's minimum length: asking for
    /// more would extend and persist the stored identifier, and app_info must not write preferences.
    /// </summary>
    private const int AppIdentifierRequestLength = 3;

    /// <summary>
    /// Number of identifier bytes the 2-byte protocols use (MouldKing, JieStar, PowerBox).
    /// </summary>
    private const int ShortProtocolLength = 2;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public AppInfoTool(IAppEnvironment environment, IDeviceManager deviceManager, McpRuntimeState state, TraceBuffer trace, BleTrafficBuffer ble, Lazy<IAppIdentifierService> appIdentifier)
    {
        _environment = environment;
        _deviceManager = deviceManager;
        _state = state;
        _trace = trace;
        _ble = ble;
        _appIdentifier = appIdentifier; // lazy: a failing resolve must only null the field, not the whole tool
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
            ["appIdentifier"] = ReadAppIdentifier(),
            ["deviceCount"] = ToolJson.Snapshot(_deviceManager.Devices).Count,
            ["mcp"] = new JsonObject
            {
                ["protocolVersion"] = McpProtocolHandler.SupportedVersions[0],
                ["serverVersion"] = McpServerVersion.Current,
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

    /// <summary>
    /// Reads the app identifier (read-only, first 3 bytes) and maps it to the per-vendor byte lengths.
    /// Returns null if the service cannot be resolved or read.
    /// </summary>
    private JsonNode? ReadAppIdentifier()
    {
        try
        {
            var bytes = _appIdentifier.Value.GetAppId(AppIdentifierRequestLength).ToArray();
            var full = Convert.ToHexString(bytes);
            var short2 = Convert.ToHexString(bytes, 0, ShortProtocolLength);
            return new JsonObject
            {
                ["hex"] = full,
                ["mouldKing"] = short2,
                ["jieStar"] = short2,
                ["powerBox"] = short2,
                ["caDA"] = full,
            };
        }
        catch
        {
            // Unknown identifier is reported as null.
            return null;
        }
    }
}
