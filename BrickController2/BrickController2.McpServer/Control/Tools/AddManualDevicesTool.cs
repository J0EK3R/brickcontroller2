// Tool add_manual_devices: creates manual devices like the apply button of the page "Manually add devices".
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Creates manual devices through <c>IDeviceManager.CreateDeviceAsync</c> with the factory data of <c>IManualDeviceManager</c>:
/// the same call, default name and (empty) settings as the page, so the device is stored in the database and shows up in the
/// device list at once (the core adds it to the collection on the UI thread itself). Every requested device gets its own
/// status (<c>added</c>, <c>already_exists</c>, <c>unknown</c>, <c>failed</c>); one bad id does not stop the others.
/// An open "Manually add devices" page stays valid: it only creates entries it still shows as missing, and the core skips
/// devices that exist.
/// </summary>
public sealed class AddManualDevicesTool : ControlToolBase
{
    /// <summary>
    /// Largest number of ids per call.
    /// </summary>
    public const int MaxIds = 100;

    private static readonly string[] Properties = ["ids", "deviceType"];

    private readonly DeviceManagementGate _management;
    private readonly ManualDeviceCatalog _catalog;
    private readonly ControlAudit _audit;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public AddManualDevicesTool(ControlGate gate, IDeviceManager devices, ControlSession session, DeviceManagementGate management, ManualDeviceCatalog catalog, ControlAudit audit)
        : base(gate, devices, session)
    {
        _management = management;
        _catalog = catalog;
        _audit = audit;
    }

    /// <inheritdoc />
    public override string Name => "add_manual_devices";

    /// <inheritdoc />
    public override string Description =>
        "Creates manual devices like the page 'Manually add devices' (needs 'allow control'), same default names and settings. Give ids (from list_manual_devices, e.g. \"MK6#Device1\") and/or deviceType "
        + "(adds every manual device of that type, e.g. \"MK6\"); at least one. Answer: results[] (deviceId, status = added | already_exists | unknown | failed, name, message for failed/unknown) and counts "
        + "added/alreadyExisting/unknown/failed. One bad id does not stop the others. Existing devices are never duplicated or changed. Refused with scan_busy (a scan runs), unknown_device_type and cancelled.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("ids", ControlSchema.Array("Manual device ids as in list_manual_devices / list_devices.", ControlSchema.Text("Id such as MK6#Device1."), 1, MaxIds)),
        ("deviceType", ControlSchema.Text("Device type name, adds all manual devices of this type.")));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var args = ControlArgs.From(arguments, Properties);
        var ids = args.GetStringArray("ids", MaxIds);
        var type = args.GetString("deviceType")?.Trim();
        if (ids is null && string.IsNullOrEmpty(type))
        {
            throw new McpArgumentException("Give 'ids' and/or 'deviceType'.");
        }

        await _management.Serial.WaitAsync(cancellationToken);
        try
        {
            if (Devices.IsScanning || _management.IsScanning)
            {
                throw ControlErrors.Make(ControlErrors.ScanBusy, "A device scan is running; try again when it has finished.");
            }

            var available = _catalog.Available();
            var requests = BuildRequests(available, ids ?? [], type);
            return await AddAllAsync(requests, cancellationToken);
        }
        finally
        {
            _management.Serial.Release();
        }
    }

    // One entry per distinct requested device (case-insensitive), ids first in the given order, then the type's devices.
    private static List<(string Id, IDeviceFactoryData? Data)> BuildRequests(IReadOnlyList<IDeviceFactoryData> available, string[] ids, string? type)
    {
        var requests = new List<(string Id, IDeviceFactoryData? Data)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in ids)
        {
            var id = raw.Trim();
            if (seen.Add(id))
            {
                requests.Add((id, ManualDeviceCatalog.Find(available, id)));
            }
        }

        if (!string.IsNullOrEmpty(type))
        {
            var ofType = available.Where(d => string.Equals(d.DeviceType.ToString(), type, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (ofType.Length == 0)
            {
                var known = string.Join(", ", available.Select(d => d.DeviceType.ToString()).Distinct());
                throw ControlErrors.Make(ControlErrors.UnknownDeviceType, $"'{type}' is not a manual device type here. Known: {known}.");
            }

            requests.AddRange(ofType.Where(d => seen.Add(ManualDeviceCatalog.IdOf(d))).Select(d => (ManualDeviceCatalog.IdOf(d), (IDeviceFactoryData?)d)));
        }

        return requests;
    }

    // Creates the devices one by one (like the page) and collects a status for each.
    private async Task<JsonObject> AddAllAsync(List<(string Id, IDeviceFactoryData? Data)> requests, CancellationToken token)
    {
        var results = new JsonArray();
        var counts = new Dictionary<string, int> { ["added"] = 0, ["already_exists"] = 0, ["unknown"] = 0, ["failed"] = 0 };
        foreach (var (id, data) in requests)
        {
            if (token.IsCancellationRequested)
            {
                _audit.Info($"add_manual_devices cancelled after {results.Count} of {requests.Count}");
                throw ControlErrors.Make(ControlErrors.Cancelled, $"The request was cancelled after {results.Count} of {requests.Count} devices; the devices reported so far are stored.");
            }

            var (status, message) = data is null
                ? ("unknown", "Not a manual device of this build (see list_manual_devices).")
                : await AddOneAsync(data);
            counts[status]++;
            var entry = new JsonObject { ["deviceId"] = data is null ? id : ManualDeviceCatalog.IdOf(data), ["status"] = status };
            if (data is not null)
            {
                entry["name"] = data.Name;
            }

            if (message is not null)
            {
                entry["message"] = message;
            }

            results.Add(entry);
        }

        _audit.Info($"add_manual_devices added={counts["added"]} existing={counts["already_exists"]} unknown={counts["unknown"]} failed={counts["failed"]}");
        return new JsonObject
        {
            ["results"] = results,
            ["added"] = counts["added"],
            ["alreadyExisting"] = counts["already_exists"],
            ["unknown"] = counts["unknown"],
            ["failed"] = counts["failed"],
        };
    }

    // The page's call; the core stores the device and adds it to the collection on the UI thread.
    private async Task<(string Status, string? Message)> AddOneAsync(IDeviceFactoryData data)
    {
        if (_catalog.Exists(data))
        {
            return ("already_exists", null);
        }

        try
        {
            await Devices.CreateDeviceAsync(data.DeviceType, data.Name, data.Address, data.DeviceData);
        }
        catch (Exception ex)
        {
            _audit.Warning($"add_manual_devices dev={ManualDeviceCatalog.IdOf(data)} failed {ex.GetType().Name}: {ex.Message}");
            return ("failed", $"The device could not be created ({ex.Message}).");
        }

        // The core silently creates nothing when the device factory returns no device: check the result.
        return _catalog.Exists(data)
            ? ("added", null)
            : ("failed", "The app did not create the device (not supported on this platform).");
    }
}
