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
    private static readonly string[] Properties = ["maxSets", "dwellMs", "repeatBudgetMs", "minUpdateIntervalMs", "resetCounters"];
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
        + "tuning values, counters since app start or resetCounters, and per stream the set, hand-over count, longest/average delay between a changed value and the set operation, longest time without a set, timings (longest synchronous slot calls by kind, longest scheduling round, timer lateness, heartbeat lateness, GC, per set the last start/update/stop callback with time and status, last issued update, updates issued, callbacks received and missing; reset by resetCounters). "
        + "Optional arguments change values at runtime and need 'allow control' (not persisted): maxSets 1..32 (lowering below the stream count forces multiplexing), "
        + "dwellMs, repeatBudgetMs, minUpdateIntervalMs (spacing the handlers keep between two updates of a stream, reported in settings), resetCounters.";

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("maxSets", ControlSchema.Integer("Largest number of advertising sets to use.", 1, 32, 32)),
        ("dwellMs", ControlSchema.Integer("Time a telegram stays on a set when multiplexing.", 20, 1000, 120)),
        ("repeatBudgetMs", ControlSchema.Integer("Time within which every stream should be repeated when multiplexing.", 100, 2000, 500)),
        ("minUpdateIntervalMs", ControlSchema.Integer("Minimum spacing the handlers keep between two updates of a stream.", 20, 1000, 100)),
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
        args.Has("maxSets") ? args.GetInt("maxSets", 32, 1, 32) : null,
        args.Has("dwellMs") ? args.GetInt("dwellMs", 120, 20, 1000) : null,
        args.Has("repeatBudgetMs") ? args.GetInt("repeatBudgetMs", 500, 100, 2000) : null,
        args.GetBool("resetCounters", false),
        args.Has("minUpdateIntervalMs") ? args.GetInt("minUpdateIntervalMs", 100, 20, 1000) : null);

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
                ["maxSets"] = s.Settings.MaxSets,
                ["dwellMs"] = s.Settings.DwellMs,
                ["repeatBudgetMs"] = s.Settings.RepeatBudgetMs,
                ["overdueAfterMs"] = s.Settings.OverdueAfterMs,
                ["hotWindowMs"] = s.Settings.HotWindowMs,
                ["startTimeoutMs"] = s.Settings.StartTimeoutMs,
                ["minUpdateIntervalMs"] = s.Settings.MinUpdateIntervalMs,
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
            },
            ["timings"] = DescribeTimings(s.Timings),
            ["streamList"] = streams,
        };
    }

    // The longest values with the time they happened: where does a delay of the scheduling come from?
    private static JsonObject DescribeTimings(AdvertisingShaperTimings t) => new()
    {
        ["syncUpdateMs"] = Max(t.SyncUpdate),
        ["syncStartMs"] = Max(t.SyncStart),
        ["syncStopMs"] = Max(t.SyncStop),
        ["roundMs"] = Max(t.Round),
        ["timerLatenessMs"] = Max(t.TimerLateness),
        ["heartbeatLatenessMs"] = Max(t.HeartbeatLateness),
        ["gc"] = new JsonObject { ["gen0"] = t.GcGen0, ["gen1"] = t.GcGen1, ["gen2"] = t.GcGen2, ["pauseMs"] = Round(t.GcPauseMs) },
        ["sets"] = DescribeSets(t.SetCallbacks),
    };

    // Per set: does a set that stays silent still get its callbacks? (counted since the set was created)
    private static JsonArray DescribeSets(System.Collections.Generic.IReadOnlyList<AdvertisingSlotCallbackInfo?>? sets)
    {
        var result = new JsonArray();
        for (var i = 0; i < (sets?.Count ?? 0); i++)
        {
            if (sets![i] is not { } c)
            {
                continue;
            }

            result.Add(new JsonObject
            {
                ["set"] = i,
                ["lastStart"] = Stamp(c.LastStart),
                ["lastUpdateCallback"] = Stamp(c.LastUpdate),
                ["lastStop"] = Stamp(c.LastStop),
                ["lastUpdateIssuedAt"] = c.LastUpdateIssuedAt is { } at ? ToolJson.Timestamp(at) : null,
                ["updatesIssued"] = c.UpdatesIssued,
                ["callbacksReceived"] = c.CallbacksReceived,
                ["callbacksMissing"] = c.CallbacksMissing,
            });
        }

        return result;
    }

    private static JsonObject? Stamp(AdvertisingCallbackStamp? s)
        => s is null ? null : new JsonObject { ["at"] = ToolJson.Timestamp(s.At), ["status"] = s.Status };

    private static JsonObject Max(AdvertisingTimingMax m) => new()
    {
        ["count"] = m.Count,
        ["maxMs"] = Round(m.MaxMs),
        ["at"] = m.At is { } at ? ToolJson.Timestamp(at) : null,
    };

    private static double Round(double value) => System.Math.Round(value, 1);
}
