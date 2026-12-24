// Tool list_manual_devices: lists the devices of the page "Manually add devices" (read-only).
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Lists what <c>add_manual_devices</c> can create: the available entries of <c>IManualDeviceManager</c> in the order of the
/// page, each with <c>exists</c> (a stored device has the same type and address). It changes nothing and needs no
/// "allow control", like <c>list_devices</c>.
/// </summary>
public sealed class ListManualDevicesTool : IMcpTool
{
    private readonly ManualDeviceCatalog _catalog;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ListManualDevicesTool(ManualDeviceCatalog catalog)
    {
        _catalog = catalog;
    }

    /// <inheritdoc />
    public string Name => "list_manual_devices";

    /// <inheritdoc />
    public string Description =>
        "Lists the devices that cannot be scanned and are added by hand on the app page 'Manually add devices' (page order): deviceId (as in list_devices), deviceType, vendor, typeName, address, "
        + "name (the default name the app gives), exists (already stored). Read-only. Add them with add_manual_devices.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => ControlSchema.Object([]);

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        ControlArgs.From(arguments);
        var devices = _catalog.Available().Select(d => (JsonNode)_catalog.Describe(d)).ToArray();
        var existing = devices.Count(d => d!["exists"]!.GetValue<bool>());
        return Task.FromResult(new JsonObject { ["devices"] = new JsonArray(devices), ["total"] = devices.Length, ["existing"] = existing });
    }
}
