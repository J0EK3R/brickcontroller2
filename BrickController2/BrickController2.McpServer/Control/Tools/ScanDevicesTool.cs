// Tool scan_devices: scans for devices and stores new ones like the scan of the devices page.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Runs <c>IDeviceManager.ScanAsync</c> for a bounded time. The core stores every new device (repository and device list);
/// a device that is already known is skipped silently, so the answer lists only the devices that were added.
/// Scanning needs no UI thread: the core marshals its collection changes itself.
/// </summary>
public sealed class ScanDevicesTool : ControlToolBase
{
    private const int DefaultSeconds = 8;
    private const int MaxSeconds = 30;
    private static readonly string[] Properties = ["durationSeconds"];

    private readonly DeviceManagementGate _management;
    private readonly RawAdvertiser _advertiser;
    private readonly ControlAudit _audit;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ScanDevicesTool(ControlGate gate, IDeviceManager devices, ControlSession session, DeviceManagementGate management, RawAdvertiser advertiser, ControlAudit audit, TimeProvider time)
        : base(gate, devices, session)
    {
        _management = management;
        _advertiser = advertiser;
        _audit = audit;
        _time = time;
    }

    /// <inheritdoc />
    public override string Name => "scan_devices";

    /// <inheritdoc />
    public override string Description =>
        $"Scans for devices for durationSeconds (1..{MaxSeconds}, default {DefaultSeconds}) like the scan of the devices page (needs 'allow control') and stores new ones. "
        + "Answer: added[] (deviceId, name, deviceType, address), knownBefore, total, scanOk (false = the scan reported an error; the added devices are kept). Devices that are already stored are not listed. "
        + "Refused with scan_busy (a scan already runs), bluetooth_off, advertise_busy (an advertise_raw runs) and cancelled.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("durationSeconds", ControlSchema.Integer($"Scan time in seconds, 1..{MaxSeconds}.", 1, MaxSeconds, DefaultSeconds)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var seconds = ControlArgs.From(arguments, Properties).GetInt("durationSeconds", DefaultSeconds, 1, MaxSeconds);

        if (Devices.IsScanning || !_management.TryBeginScan())
        {
            throw ControlErrors.Make(ControlErrors.ScanBusy, "A device scan is already running (devices page or another scan_devices call).");
        }

        try
        {
            if (_advertiser.IsActive)
            {
                throw ControlErrors.Make(ControlErrors.AdvertiseBusy, "An advertise_raw advertisement is running; wait for it to end before scanning.");
            }

            if (!await Devices.IsBluetoothOnAsync())
            {
                throw ControlErrors.Make(ControlErrors.BluetoothOff, "Bluetooth is switched off.");
            }

            return await ScanAsync(seconds, cancellationToken);
        }
        finally
        {
            _management.EndScan();
        }
    }

    // Runs the scan until the time is over and reports the devices that appeared meanwhile.
    private async Task<JsonObject> ScanAsync(int seconds, CancellationToken token)
    {
        var before = ToolJson.Snapshot(Devices.Devices).Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The scan ends when its token is cancelled: by the time limit (the normal end) or by the request.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
        var scanOk = true;
        try
        {
            scanOk = await Devices.ScanAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // the time limit ended the scan: the regular case
        }
        catch (OperationCanceledException)
        {
            throw CancelledError();
        }

        // The scan swallows its cancellation, so look at the request token itself.
        if (token.IsCancellationRequested)
        {
            throw CancelledError();
        }

        var all = ToolJson.Snapshot(Devices.Devices);
        var added = all.Where(d => !before.Contains(d.Id)).ToList();
        _audit.Info($"scan_devices duration={seconds}s added={added.Count} ok={scanOk}");

        var result = new JsonObject
        {
            ["durationSeconds"] = seconds,
            ["added"] = new JsonArray(added.Select(d => (JsonNode)Brief(d)).ToArray()),
            ["knownBefore"] = before.Count,
            ["total"] = all.Count,
            ["scanOk"] = scanOk,
        };
        if (!scanOk)
        {
            result["warning"] = "The scan reported an error (as the app's 'error during scanning'); the devices found so far are kept.";
        }

        return result;
    }

    private static Exception CancelledError() => ControlErrors.Make(ControlErrors.Cancelled, "The request was cancelled; devices found so far are stored.");

    /// <summary>
    /// Short description of a device for the management tools.
    /// </summary>
    /// <param name="device">The device.</param>
    internal static JsonObject Brief(Device device) => new()
    {
        ["deviceId"] = device.Id,
        ["name"] = device.Name,
        ["deviceType"] = device.DeviceType.ToString(),
        ["address"] = device.Address,
    };
}
