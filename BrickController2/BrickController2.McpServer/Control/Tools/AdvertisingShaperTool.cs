// Tool advertising_shaper: state, counters and runtime tuning of the advertising shaper (test builds).
using System;
using System.Linq;
using BrickController2.McpServer.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Reads the state of the advertising shaper (streams, sets, set limit, mode, counters, per stream delays) and, when
/// "allow control" is on, changes its tuning values at runtime and restarts advertising sets. Without arguments it only reads.
/// Changes are not persisted.
/// Platforms without a shaper answer <c>supported=false</c>.
/// </summary>
public sealed class AdvertisingShaperTool : IMcpTool
{
    private static readonly string[] Properties = ["maxSets", "dwellMs", "repeatBudgetMs", "minUpdateIntervalMs", "resetCounters", "restartSet", "restartAllSets", "advertisingIntervalMs", "advertisingType"];
    private readonly ControlGate _gate;
    private readonly IAdvertisingShaperDiagnostics? _diagnostics;
    private readonly IRuntimeLoadDiagnostics? _runtime;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="gate">Policy gate (needed for changes only).</param>
    /// <param name="diagnostics">The shaper of the platform, null if the platform has none.</param>
    /// <param name="runtime">Thread pool and timer measurements of the process, null if the platform has none.</param>
    public AdvertisingShaperTool(ControlGate gate, IAdvertisingShaperDiagnostics? diagnostics = null, IRuntimeLoadDiagnostics? runtime = null)
    {
        _runtime = runtime;
        _gate = gate;
        _diagnostics = diagnostics;
    }

    /// <inheritdoc />
    public string Name => "advertising_shaper";

    /// <inheritdoc />
    public string Description =>
        "Diagnostics of the advertising shaper (Android, Linux). Without arguments: streams, running sets, set limit (null = unknown), mode, overload, pinned streams, "
        + "tuning values, counters since app start or resetCounters, and per stream the set, hand-over count, longest/average delay between a changed value and the set operation, longest time without a set, timings (longest synchronous slot calls by kind, longest scheduling round, timer lateness, heartbeat lateness, GC, per set the last start/update/stop callback with time and status, last issued update, updates issued, callbacks received and missing; reset by resetCounters). Where the platform measures it, 'runtime' holds the longest thread-pool queue wait, dedicated-thread sleep lateness and Task.Delay lateness of the process with the pool counters, to tell a starved pool from a slow operating system. "
        + "Optional arguments change values at runtime and need 'allow control' (not persisted): maxSets 1..32 (lowering below the stream count forces multiplexing), "
        + "dwellMs, repeatBudgetMs, minUpdateIntervalMs (spacing the handlers keep between two updates of a stream, default 20 ms, reported in settings), resetCounters. "
        + "Experiments on a silent phone: restartSet (set number as in timings.sets) or restartAllSets stop the Android set(s) and start them again with the latest telegram of their streams; devices stay connected, no update is lost; restartAllSets stops ALL sets first and only then starts them one by one; the answer lists per set whether it started ('restart'). "
        + "advertisingIntervalMs (20..1000, 0 = as requested by the device; Android refuses intervals below 100 ms, such a set starts with 100 ms, see startedIntervalMs) and advertisingType (connectable = default, scannable, nonconnectable) are used at the NEXT START of a set, so they take effect with a restart (or when a set is created); settings report them and timings.sets what each set was really started with (startedType, startedIntervalMs).";

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("maxSets", ControlSchema.Integer("Largest number of advertising sets to use.", 1, 32, 32)),
        ("dwellMs", ControlSchema.Integer("Time a telegram stays on a set when multiplexing.", 20, 1000, 120)),
        ("repeatBudgetMs", ControlSchema.Integer("Time within which every stream should be repeated when multiplexing.", 100, 2000, 500)),
        ("minUpdateIntervalMs", ControlSchema.Integer("Minimum spacing the handlers keep between two updates of a stream.", 20, 1000, 20)),
        ("resetCounters", ControlSchema.Boolean("Set all counters to zero.", false)),
        ("restartSet", ControlSchema.Integer("Stop one running set (number as in timings.sets) and start it again with the latest telegram of its stream.", 0, 31)),
        ("restartAllSets", ControlSchema.Boolean("Stop ALL running sets first, then start them again one by one with the latest telegrams.", false)),
        ("advertisingIntervalMs", ControlSchema.Integer("Advertising interval of sets started from now on (take effect with a restart); 0 = the interval the device requests.", 0, 1000, 0)),
        ("advertisingType", Schema.String("Advertising type of sets started from now on (take effect with a restart): connectable (default), scannable, nonconnectable.", "connectable", "scannable", "nonconnectable")));

    /// <inheritdoc />
    public async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        if (_diagnostics is null)
        {
            var unsupported = new JsonObject { ["supported"] = false, ["message"] = "Not supported: this platform has no advertising shaper." };
            AddRuntime(unsupported, reset: false);
            return unsupported;
        }

        // everything is validated before anything is applied
        var args = ControlArgs.From(arguments, Properties);
        var change = Parse(args);
        var restart = ParseRestart(args, _diagnostics.GetSnapshot().Sets);
        if (change != new AdvertisingShaperChange() || restart is not null)
        {
            _gate.RequireControl();
        }

        if (change != new AdvertisingShaperChange())
        {
            _diagnostics.Apply(change);
        }

        // the runtime numbers belong to the same measuring period as the shaper counters
        var resetRuntime = args.GetBool("resetCounters", false);

        // the restart comes after the change, so a new interval / type is used by it
        var restarted = restart is null ? null : await _diagnostics.RestartSetsAsync(restart, cancellationToken).ConfigureAwait(false);
        var answer = Describe(_diagnostics.GetSnapshot());
        AddRuntime(answer, resetRuntime);
        if (restarted is not null)
        {
            answer["restart"] = DescribeRestart(restarted);
        }

        return answer;
    }

    // Adds the thread pool / timer measurements of the process (platforms that measure them), optionally starting a new period.
    private void AddRuntime(JsonObject answer, bool reset)
    {
        if (_runtime is null)
        {
            return;
        }

        if (reset)
        {
            _runtime.Reset();
        }

        var r = _runtime.GetSnapshot();
        answer["runtime"] = new JsonObject
        {
            ["poolQueueLatencyMs"] = Math.Round(r.PoolQueueLatencyMs, 1),
            ["poolQueueLatencyAt"] = r.PoolQueueLatencyAt is { } a ? ToolJson.Timestamp(a) : null,
            ["threadSleepLatenessMs"] = Math.Round(r.ThreadSleepLatenessMs, 1),
            ["threadSleepLatenessAt"] = r.ThreadSleepLatenessAt is { } b ? ToolJson.Timestamp(b) : null,
            ["timerLatenessMs"] = Math.Round(r.TimerLatenessMs, 1),
            ["timerLatenessAt"] = r.TimerLatenessAt is { } c ? ToolJson.Timestamp(c) : null,
            ["maxPendingWorkItems"] = r.MaxPendingWorkItems,
            ["maxPoolThreads"] = r.MaxThreads,
            ["poolThreadsNow"] = r.ThreadsNow,
            ["pendingNow"] = r.PendingNow,
            ["minWorkerThreads"] = r.MinWorkerThreads,
            ["stallsOver300Ms"] = r.StallsOver300Ms,
            ["stallsWithBacklog"] = r.StallsWithBusyPool,
        };
    }

    // The sets to restart: null = no restart requested, an empty list is never returned (restartAllSets with no set is a no-op answer).
    private static System.Collections.Generic.IReadOnlyList<int>? ParseRestart(ControlArgs args, int runningSets)
    {
        var all = args.GetBool("restartAllSets", false);
        if (args.Has("restartSet") && all)
        {
            throw new McpArgumentException("Use either restartSet or restartAllSets, not both.");
        }

        if (args.Has("restartSet"))
        {
            var set = args.GetInt("restartSet", 0, 0, 31);
            return set < runningSets ? [set] : throw new McpArgumentException($"restartSet {set}: no such set ({runningSets} running, numbers start at 0).");
        }

        return all ? Enumerable.Range(0, runningSets).ToList() : null;
    }

    private static JsonObject DescribeRestart(AdvertisingRestartResult result)
    {
        var sets = new JsonArray();
        foreach (var set in result.Sets)
        {
            sets.Add(new JsonObject { ["set"] = set.Set, ["started"] = set.Started, ["stopConfirmed"] = set.StopConfirmed, ["note"] = set.Note });
        }

        return new JsonObject { ["restarted"] = sets, ["allStarted"] = result.Sets.All(s => s.Started) };
    }

    // Validates every argument before anything is applied.
    private static AdvertisingShaperChange Parse(ControlArgs args) => new(
        args.Has("maxSets") ? args.GetInt("maxSets", 32, 1, 32) : null,
        args.Has("dwellMs") ? args.GetInt("dwellMs", 120, 20, 1000) : null,
        args.Has("repeatBudgetMs") ? args.GetInt("repeatBudgetMs", 500, 100, 2000) : null,
        args.GetBool("resetCounters", false),
        args.Has("minUpdateIntervalMs") ? args.GetInt("minUpdateIntervalMs", 20, 20, 1000) : null,
        args.Has("advertisingIntervalMs") ? ParseAdvertisingInterval(args) : null,
        args.Has("advertisingType") ? ParseAdvertisingType(args.GetString("advertisingType")!) : null);

    // 0 = the interval the device requests, otherwise 20..1000 ms.
    private static int ParseAdvertisingInterval(ControlArgs args)
    {
        var value = args.GetInt("advertisingIntervalMs", 0, 0, 1000);
        return value is > 0 and < 20 ? throw new McpArgumentException("Argument 'advertisingIntervalMs' must be 0 or between 20 and 1000.") : value;
    }

    private static AdvertisingSetType ParseAdvertisingType(string text) => text.ToLowerInvariant() switch
    {
        "connectable" => AdvertisingSetType.Connectable,
        "scannable" => AdvertisingSetType.Scannable,
        "nonconnectable" => AdvertisingSetType.NonConnectable,
        _ => throw new McpArgumentException("Argument 'advertisingType' must be connectable, scannable or nonconnectable."),
    };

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
                ["advertisingIntervalMs"] = s.Settings.AdvertisingIntervalMs,
                ["advertisingType"] = s.Settings.AdvertisingType.ToString().ToLowerInvariant(),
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
                ["startedType"] = c.StartedType?.ToLowerInvariant(),
                ["startedIntervalMs"] = c.StartedIntervalMs is { } started ? Round(started) : null,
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
