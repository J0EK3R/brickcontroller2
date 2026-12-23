// Tool rename_device: renames a stored device like the rename dialog of the device page.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Renames a device through <c>Device.RenameDeviceAsync</c> (repository and <c>Name</c>). The name is trimmed; empty names,
/// control characters and names longer than 100 characters are refused (the length cap is an MCP side sanity limit, the app
/// has none). Duplicate names are allowed like in the app. Refused for every connected or busy device.
/// </summary>
public sealed class RenameDeviceTool : ControlToolBase
{
    /// <summary>
    /// Longest accepted name (MCP side sanity limit, not an app rule).
    /// </summary>
    public const int MaxNameLength = 100;

    private static readonly string[] Properties = ["deviceId", "name"];

    private readonly DeviceManagementGate _management;
    private readonly DeviceStateGuard _stateGuard;
    private readonly ControlAudit _audit;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public RenameDeviceTool(ControlGate gate, IDeviceManager devices, ControlSession session, DeviceManagementGate management, DeviceStateGuard stateGuard, ControlAudit audit)
        : base(gate, devices, session)
    {
        _management = management;
        _stateGuard = stateGuard;
        _audit = audit;
    }

    /// <inheritdoc />
    public override string Name => "rename_device";

    /// <inheritdoc />
    public override string Description =>
        $"Renames a stored device like the app (needs 'allow control'). The name is trimmed, 1..{MaxNameLength} characters, no control characters; duplicates are allowed. "
        + "Answer: deviceId, oldName, name, changed. Refused with device_in_use (connected by the app or by MCP - disconnect_device first - or open on a page / used by a creation), "
        + "device_busy (connecting, disconnecting, calibrating, driven), scan_busy (a scan runs), unknown_device and rename_failed.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["deviceId", "name"],
        ("deviceId", ControlSchema.Text("Device id from list_devices.")),
        ("name", ControlSchema.Text($"New name, 1..{MaxNameLength} characters.", MaxNameLength)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var args = ControlArgs.From(arguments, Properties);
        var device = FindDevice(args.GetRequiredString("deviceId"));
        var name = ValidateName(args.GetString("name"));

        await _management.Serial.WaitAsync(cancellationToken);
        try
        {
            RequireNoScan();
            await _stateGuard.CheckAsync(device, allowMcpConnected: false, cancellationToken);
            return await RenameAsync(device, name);
        }
        finally
        {
            _management.Serial.Release();
        }
    }

    // Trims and validates the new name.
    private static string ValidateName(string? raw)
    {
        var name = raw?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new McpArgumentException("Argument 'name' must not be empty.");
        }

        if (name.Length > MaxNameLength)
        {
            throw new McpArgumentException($"Argument 'name' is longer than {MaxNameLength} characters.");
        }

        return name.Any(char.IsControl) ? throw new McpArgumentException("Argument 'name' must not contain control characters.") : name;
    }

    // The device list changes while a scan runs; rename waits for the end of the scan.
    private void RequireNoScan()
    {
        if (Devices.IsScanning || _management.IsScanning)
        {
            throw ControlErrors.Make(ControlErrors.ScanBusy, "A device scan is running; try again when it has finished.");
        }
    }

    // Writes the name (skipped when it is unchanged).
    private async Task<JsonObject> RenameAsync(Device device, string name)
    {
        var oldName = device.Name;
        var changed = !string.Equals(oldName, name, System.StringComparison.Ordinal);
        if (changed)
        {
            try
            {
                await device.RenameDeviceAsync(name);
            }
            catch (System.Exception ex)
            {
                _audit.Warning($"rename_device dev={device.Id} failed {ex.GetType().Name}: {ex.Message}");
                throw ControlErrors.Make(ControlErrors.RenameFailed, $"The name could not be stored ({ex.Message}); read it again with list_devices.");
            }

            _audit.Info($"rename_device dev={device.Id} '{oldName}'->'{name}'");
        }

        return new JsonObject { ["deviceId"] = device.Id, ["oldName"] = oldName, ["name"] = name, ["changed"] = changed };
    }
}
