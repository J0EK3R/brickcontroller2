// Tool advertising_shaper: read-only state of the advertising shaper of the platform (Linux host).
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Protocol;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Reports what the advertising shaper currently does: started streams, running sets per kind, the set limit the platform
/// accepted so far (null = not known yet), whether the sets are shared in turns (multiplexing) and whether even fair rotation
/// exceeds the repeat budget. It changes nothing and needs no "allow control". Platforms without a shaper answer
/// <c>supported=false</c>.
/// </summary>
public sealed class AdvertisingShaperTool : IMcpTool
{
    private readonly IAdvertisingShaperDiagnostics? _diagnostics;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="diagnostics">The shaper of the platform, null if the platform registered none.</param>
    public AdvertisingShaperTool(IAdvertisingShaperDiagnostics? diagnostics = null)
    {
        _diagnostics = diagnostics;
    }

    /// <inheritdoc />
    public string Name => "advertising_shaper";

    /// <inheritdoc />
    public string Description =>
        "State of the advertising shaper (Linux host; the shaper is off unless the host is configured to use it): supported, streams (started advertising devices), "
        + "nonConnectableSets and connectableSets (running hardware sets per kind), setLimit (sets the platform accepted at most, null = not known yet), "
        + "mode (multiplexing = more streams than sets, sets are shared in turns; dedicated = every stream has a set; idle = no stream), overloaded, maxSets and dwellMs (configured upper limit of sets, dwell of a telegram on a set). "
        + "Read-only. Platforms without a shaper answer supported=false.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => ControlSchema.Object([]);

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        ControlArgs.From(arguments);
        if (_diagnostics is null)
        {
            return Task.FromResult(new JsonObject { ["supported"] = false, ["message"] = "Not supported: this platform has no advertising shaper." });
        }

        var status = _diagnostics.GetStatus();
        return Task.FromResult(new JsonObject
        {
            ["supported"] = true,
            ["streams"] = status.Streams,
            ["nonConnectableSets"] = status.NonConnectableSets,
            ["connectableSets"] = status.ConnectableSets,
            ["setLimit"] = status.SetLimit,
            ["mode"] = status.Streams == 0 ? "idle" : status.Multiplexing ? "multiplexing" : "dedicated",
            ["overloaded"] = status.Overloaded,
            ["maxSets"] = status.MaxSets,
            ["dwellMs"] = status.DwellMs,
        });
    }
}
