// Tool delete_device: deletes a stored device like the delete action of the devices page.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Deletes a device through <c>IDeviceManager.DeleteDeviceAsync</c>. Like the app it does not cascade: creations keep the
/// device id and show the device as missing. The answer lists the creations and profiles that reference the device so the
/// caller knows. Refused for every connected or busy device.
/// </summary>
public sealed class DeleteDeviceTool : ControlToolBase
{
    private static readonly string[] Properties = ["deviceId"];
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(5);

    private readonly DeviceManagementGate _management;
    private readonly DeviceStateGuard _stateGuard;
    private readonly OutputLeaseManager _leases;
    private readonly Lazy<ICreationManager> _creations;
    private readonly ControlAudit _audit;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public DeleteDeviceTool(ControlGate gate, IDeviceManager devices, ControlSession session, DeviceManagementGate management, DeviceStateGuard stateGuard,
        OutputLeaseManager leases, Lazy<ICreationManager> creations, ControlAudit audit)
        : base(gate, devices, session)
    {
        _management = management;
        _stateGuard = stateGuard;
        _leases = leases;
        _creations = creations;
        _audit = audit;
    }

    /// <inheritdoc />
    public override string Name => "delete_device";

    /// <inheritdoc />
    public override string Description =>
        "Deletes a stored device like the app (needs 'allow control'); it can be found again with scan_devices. No cascade: creations keep the reference and show the device as Missing; "
        + "the answer lists them in referencedBy[] (creation, profile). Refused with device_in_use (connected by the app or by MCP - disconnect_device first - or open on a page / used by a creation), "
        + "device_busy (connecting, disconnecting, calibrating, driven), scan_busy (a scan runs), unknown_device, ui_unavailable and delete_failed.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["deviceId"],
        ("deviceId", ControlSchema.Text("Device id from list_devices.")));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var device = FindDevice(ControlArgs.From(arguments, Properties).GetRequiredString("deviceId"));

        await _management.Serial.WaitAsync(cancellationToken);
        try
        {
            if (Devices.IsScanning || _management.IsScanning)
            {
                throw ControlErrors.Make(ControlErrors.ScanBusy, "A device scan is running; try again when it has finished.");
            }

            await _stateGuard.CheckAsync(device, allowMcpConnected: false, cancellationToken);
            var references = FindReferences(device);
            await DeleteAsync(device, cancellationToken);
            return Describe(device, references);
        }
        finally
        {
            _management.Serial.Release();
        }
    }

    // Distinct creation/profile pairs whose actions point to the device.
    private JsonArray FindReferences(Device device)
    {
        var found = _creations.Value.Creations.ToArray()
            .SelectMany(creation => creation.ControllerProfiles.ToArray()
                .Where(profile => profile.ControllerEvents.ToArray().Any(e => e.ControllerActions.ToArray()
                    .Any(a => string.Equals(a.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase))))
                .Select(profile => (Creation: creation.Name, Profile: profile.Name)))
            .Distinct();
        return new JsonArray(found.Select(f => (JsonNode)new JsonObject { ["creation"] = f.Creation, ["profile"] = f.Profile }).ToArray());
    }

    // Removes the device on the UI thread like the page does.
    private async Task DeleteAsync(Device device, CancellationToken token)
    {
        try
        {
            await Session.Dispatcher.InvokeAsync(() => Devices.DeleteDeviceAsync(device), DispatchTimeout, token);
        }
        catch (UiDispatchTimeoutException)
        {
            throw ControlErrors.Make(ControlErrors.UiUnavailable, "The UI thread did not pick up the work; nothing was deleted.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _audit.Warning($"delete_device dev={device.Id} failed {ex.GetType().Name}: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.DeleteFailed, $"The device could not be deleted ({ex.Message}); check list_devices.");
        }

        // Nothing is leased any more (the guard ruled it out); drop defensively so no entry outlives the device.
        _leases.DropDevice(device.Id, "deleted");
        _audit.Info($"delete_device dev={device.Id} name='{device.Name}'");
    }

    private static JsonObject Describe(Device device, JsonArray references)
    {
        var result = new JsonObject { ["deviceId"] = device.Id, ["name"] = device.Name, ["deleted"] = true, ["referencedBy"] = references };
        if (references.Count > 0)
        {
            result["note"] = "Creations keep the reference and show the device as Missing, like in the app.";
        }

        return result;
    }
}
