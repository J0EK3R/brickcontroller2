// Tool advertising_shaper: state, counters and runtime tuning of the advertising shaper (test builds).
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Reads the state of the advertising shaper (streams, sets, set limit, mode, counters, per stream delays) and, when
/// "allow control" is on, changes its tuning values at runtime. Without arguments it only reads. Changes are not persisted.
/// Platforms without a shaper answer <c>supported=false</c>.
/// </summary>
public sealed class AdvertisingShaperTool : IMcpTool
{
    private static readonly string[] Properties = ["useKick", "maxSets", "dwellMs", "kickDwellMs", "repeatBudgetMs", "resetCounters"];
    private readonly ControlGate _gate;
    private readonly IAdvertisingShaperDiagnostics? _diagnostics;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="gate">Policy gate (needed for changes only).</param>
    /// <param name="diagnostics">The shaper of the platform, null if the platform has none.</param>
    public AdvertisingShaperTool(ControlGate gate, IAdvertisingShaperDiagnostics? diagnostics = null)
    {
        _gate = gate;
        _diagnostics = diagnostics;
    }

    /// <inheritdoc />
    public string Name => "advertising_shaper";

    /// <inheritdoc />
    public string Description =>
        "Diagnostics of the Android advertising shaper. Without arguments: streams, running sets, set limit (null = unknown), mode, overload, pinned streams, "
        + "tuning values, counters since app start or resetCounters, and per stream the set, hand-over count, longest/average delay between a changed value and the set operation, longest time without a set. "
        + "Optional arguments change values at runtime and need 'allow control' (not persisted): useKick, maxSets 1..8 (lowering below the stream count forces multiplexing), "
        + "dwellMs, kickDwellMs, repeatBudgetMs, resetCounters.";

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("useKick", ControlSchema.Boolean("Switch the kick (advertising off, data, on) on or off.", false)),
        ("maxSets", ControlSchema.Integer("Largest number of advertising sets to use.", 1, 8, 8)),
        ("dwellMs", ControlSchema.Integer("Time a telegram stays on a set when multiplexing.", 20, 1000, 120)),
        ("kickDwellMs", ControlSchema.Integer("Dwell used with the kick.", 10, 1000, 50)),
        ("repeatBudgetMs", ControlSchema.Integer("Time within which every stream should be repeated when multiplexing.", 100, 2000, 500)),
        ("resetCounters", ControlSchema.Boolean("Set all counters to zero.", false)));

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        if (_diagnostics is null)
        {
            return Task.FromResult(new JsonObject { ["supported"] = false, ["message"] = "Not supported: this platform has no advertising shaper." });
        }

        var args = ControlArgs.From(arguments, Properties);
        var change = Parse(args);
        if (change != new AdvertisingShaperChange())
        {
            _gate.RequireControl();
            _diagnostics.Apply(change);
        }

        return Task.FromResult(Describe(_diagnostics.GetSnapshot()));
    }

    // Validates every argument before anything is applied.
    private static AdvertisingShaperChange Parse(ControlArgs args) => new(
        args.Has("useKick") ? args.GetBool("useKick", false) : null,
        args.Has("maxSets") ? args.GetInt("maxSets", 8, 1, 8) : null,
        args.Has("dwellMs") ? args.GetInt("dwellMs", 120, 20, 1000) : null,
        args.Has("kickDwellMs") ? args.GetInt("kickDwellMs", 50, 10, 1000) : null,
        args.Has("repeatBudgetMs") ? args.GetInt("repeatBudgetMs", 500, 100, 2000) : null,
        args.GetBool("resetCounters", false));

    private static JsonObject Describe(AdvertisingShaperSnapshot s)
    {
        var streams = new JsonArray();
        foreach (var stream in s.StreamInfos)
        {
            streams.Add(new JsonObject
            {
                ["index"] = stream.Index,
                ["manufacturerId"] = stream.ManufacturerId,
                ["lastBytes"] = stream.LastBytesHex,
                ["set"] = stream.SetIndex,
                ["pinned"] = stream.Pinned,
                ["handedCount"] = stream.HandedCount,
                ["longestDelayMs"] = Round(stream.LongestDelayMs),
                ["averageDelayMs"] = Round(stream.AverageDelayMs),
                ["longestWithoutSetMs"] = Round(stream.LongestWithoutSetMs),
            });
        }

        return new JsonObject
        {
            ["supported"] = true,
            ["streams"] = s.Streams,
            ["sets"] = s.Sets,
            ["setLimit"] = s.SetLimit,
            ["startInFlight"] = s.StartInFlight,
            ["mode"] = s.Mode,
            ["overloaded"] = s.Overloaded,
            ["pinnedStreams"] = s.PinnedStreams,
            ["settings"] = new JsonObject
            {
                ["useKick"] = s.Settings.UseKick,
                ["maxSets"] = s.Settings.MaxSets,
                ["dwellMs"] = s.Settings.DwellMs,
                ["kickDwellMs"] = s.Settings.KickDwellMs,
                ["repeatBudgetMs"] = s.Settings.RepeatBudgetMs,
                ["overdueAfterMs"] = s.Settings.OverdueAfterMs,
                ["hotWindowMs"] = s.Settings.HotWindowMs,
                ["startTimeoutMs"] = s.Settings.StartTimeoutMs,
            },
            ["counters"] = new JsonObject
            {
                ["setsStarted"] = s.Counters.SetsStarted,
                ["startFailures"] = s.Counters.StartFailures,
                ["lastStartFailure"] = s.Counters.LastStartFailure,
                ["lastStartFailureAt"] = s.Counters.LastStartFailureAt is { } at ? ToolJson.Timestamp(at) : null,
                ["setsLost"] = s.Counters.SetsLost,
                ["updatesDone"] = s.Counters.UpdatesDone,
                ["updatesFailed"] = s.Counters.UpdatesFailed,
                ["updateCallbackTimeouts"] = s.Counters.UpdateCallbackTimeouts,
                ["kicksDone"] = s.Counters.KicksDone,
            },
            ["streamList"] = streams,
        };
    }

    private static double Round(double value) => System.Math.Round(value, 1);
}
