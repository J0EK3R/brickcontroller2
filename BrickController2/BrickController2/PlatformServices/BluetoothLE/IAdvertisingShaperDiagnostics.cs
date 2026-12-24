using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// Read access to the state of the advertising shaper and runtime changes of its tuning values, for diagnostics
    /// (for example the MCP tool). A platform without a shaper does not register an implementation.
    /// </summary>
    public interface IAdvertisingShaperDiagnostics
    {
        /// <summary>
        /// Takes a consistent snapshot of the shaper state and the counters.
        /// </summary>
        AdvertisingShaperSnapshot GetSnapshot();

        /// <summary>
        /// Applies runtime changes (values are not persisted). The caller validates the ranges.
        /// </summary>
        void Apply(AdvertisingShaperChange change);

        /// <summary>
        /// Stops the given advertising sets (all of them before any is started again) and starts them again with the latest
        /// telegram of their streams. Devices stay connected, streams keep their sets, no update is lost (TEST BUILD tool).
        /// </summary>
        /// <param name="sets">numbers of the sets as in <see cref="AdvertisingSlotCallbackInfo"/> order (the index in the list of running
        /// sets), null restarts every running set</param>
        /// <param name="cancellationToken">cancels the wait for busy sets; sets already stopped are still started again</param>
        /// <returns>what happened to every requested set</returns>
        Task<AdvertisingRestartResult> RestartSetsAsync(IReadOnlyList<int>? sets, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The advertising type a set is started with (mapped to the connectable / scannable flags of the legacy parameters).
    /// </summary>
    public enum AdvertisingSetType
    {
        /// <summary>connectable and scannable (ADV_IND), the behaviour of the app so far</summary>
        Connectable,

        /// <summary>scannable but not connectable (ADV_SCAN_IND)</summary>
        Scannable,

        /// <summary>neither connectable nor scannable (ADV_NONCONN_IND)</summary>
        NonConnectable,
    }

    /// <summary>
    /// Outcome of the restart of one set.
    /// </summary>
    /// <param name="Set">number of the set as requested</param>
    /// <param name="Started">true if the set runs again with the latest telegram</param>
    /// <param name="StopConfirmed">true if the platform confirmed the stop (stop callback seen); false if the wait ended without it</param>
    /// <param name="Note">reason if the set was not restarted or the start failed, null on success</param>
    public sealed record AdvertisingRestartedSet(int Set, bool Started, bool StopConfirmed, string? Note);

    /// <summary>
    /// Outcome of a restart request.
    /// </summary>
    /// <param name="Sets">one entry per requested set, in request order</param>
    public sealed record AdvertisingRestartResult(IReadOnlyList<AdvertisingRestartedSet> Sets);

    /// <summary>
    /// Runtime changes of the shaper; null leaves a value as it is.
    /// </summary>
    /// <param name="MaxSets">upper limit for the number of sets (lowering stops surplus sets, raising allows growth at once)</param>
    /// <param name="DwellMs">dwell in milliseconds</param>
    /// <param name="RepeatBudgetMs">repeat budget in milliseconds</param>
    /// <param name="ResetCounters">set all counters to zero</param>
    /// <param name="MinUpdateIntervalMs">minimum spacing in milliseconds the handlers keep between two updates of a stream</param>
    /// <param name="AdvertisingIntervalMs">advertising interval in milliseconds for the next start of a set, 0 = the value the device requests</param>
    /// <param name="AdvertisingType">advertising type for the next start of a set</param>
    public sealed record AdvertisingShaperChange(
        int? MaxSets = null,
        int? DwellMs = null,
        int? RepeatBudgetMs = null,
        bool ResetCounters = false,
        int? MinUpdateIntervalMs = null,
        int? AdvertisingIntervalMs = null,
        AdvertisingSetType? AdvertisingType = null);

    /// <summary>
    /// The tuning values that can change at runtime.
    /// </summary>
    /// <remarks>
    /// <paramref name="AdvertisingIntervalMs"/> (0 = as requested by the device) and <paramref name="AdvertisingType"/> apply to the next start of a set.
    /// </remarks>
    public sealed record AdvertisingShaperSettings(
        int MaxSets,
        int DwellMs,
        int RepeatBudgetMs,
        int OverdueAfterMs,
        int HotWindowMs,
        int StartTimeoutMs,
        int MinUpdateIntervalMs,
        int AdvertisingIntervalMs = 0,
        AdvertisingSetType AdvertisingType = AdvertisingSetType.Connectable);

    /// <summary>
    /// Cumulative counters since the start of the app or the last reset.
    /// </summary>
    public sealed record AdvertisingShaperCounters(
        long SetsStarted,
        long StartFailures,
        string? LastStartFailure,
        DateTimeOffset? LastStartFailureAt,
        long SetsLost,
        long UpdatesDone,
        long UpdatesFailed,
        long UpdateCallbackTimeouts);

    /// <summary>
    /// Longest value of one timing measurement since the start of the app or the last reset.
    /// </summary>
    /// <param name="Count">number of measurements</param>
    /// <param name="MaxMs">longest duration (or lateness) in milliseconds</param>
    /// <param name="At">time of the longest value, null if nothing was measured</param>
    public sealed record AdvertisingTimingMax(long Count, double MaxMs, DateTimeOffset? At);

    /// <summary>
    /// Timing diagnostics: where can a delay of the scheduling come from?
    /// </summary>
    /// <param name="SyncUpdate">duration of the synchronous part of a set update call (before it returns its task)</param>
    /// <param name="SyncStart">same for a set start</param>
    /// <param name="SyncStop">same for a set stop</param>
    /// <param name="Round">duration of one scheduling round</param>
    /// <param name="TimerLateness">time the scheduler timer fired later than requested</param>
    /// <param name="HeartbeatLateness">time a small periodic task (every 100 ms) ran later than requested: thread-pool and timer delay of the process</param>
    /// <param name="GcGen0">garbage collections of generation 0 since the reset</param>
    /// <param name="GcGen1">generation 1</param>
    /// <param name="GcGen2">generation 2</param>
    /// <param name="GcPauseMs">total pause of the garbage collections since the reset in milliseconds</param>
    /// <param name="SetCallbacks">callback bookkeeping of the running sets in set order (not reset by the counter reset)</param>
    public sealed record AdvertisingShaperTimings(
        AdvertisingTimingMax SyncUpdate,
        AdvertisingTimingMax SyncStart,
        AdvertisingTimingMax SyncStop,
        AdvertisingTimingMax Round,
        AdvertisingTimingMax TimerLateness,
        AdvertisingTimingMax HeartbeatLateness,
        int GcGen0,
        int GcGen1,
        int GcGen2,
        double GcPauseMs,
        IReadOnlyList<AdvertisingSlotCallbackInfo?>? SetCallbacks = null);

    /// <summary>
    /// A platform callback of one set: when it arrived and with which status.
    /// </summary>
    /// <param name="At">arrival time</param>
    /// <param name="Status">"Success", the name of the failure status, or "Stopped" for a stop callback</param>
    public sealed record AdvertisingCallbackStamp(DateTimeOffset At, string Status);

    /// <summary>
    /// Callback bookkeeping of one set, to tell whether a set that stays silent still gets its callbacks.
    /// </summary>
    /// <param name="LastStart">last start callback, null if none yet</param>
    /// <param name="LastUpdate">last callback of an update (set data), null if none yet</param>
    /// <param name="LastStop">last stop callback, null if none yet</param>
    /// <param name="LastUpdateIssuedAt">time the last update was issued to the platform</param>
    /// <param name="UpdatesIssued">number of updates issued to the platform</param>
    /// <param name="CallbacksReceived">number of callbacks received (start, update, stop)</param>
    /// <param name="CallbacksMissing">number of waits that ended without a callback (timeout)</param>
    /// <param name="StartedType">advertising type the set was really started with (null if the platform does not tell)</param>
    /// <param name="StartedIntervalMs">advertising interval in milliseconds the set was really started with (after clamping by the platform limits)</param>
    public sealed record AdvertisingSlotCallbackInfo(
        AdvertisingCallbackStamp? LastStart,
        AdvertisingCallbackStamp? LastUpdate,
        AdvertisingCallbackStamp? LastStop,
        DateTimeOffset? LastUpdateIssuedAt,
        long UpdatesIssued,
        long CallbacksReceived,
        long CallbacksMissing,
        string? StartedType = null,
        double? StartedIntervalMs = null);

    /// <summary>
    /// State of one stream (one advertising device handler).
    /// </summary>
    /// <param name="Index">position in the list of started streams</param>
    /// <param name="ManufacturerId">manufacturer id of its telegrams</param>
    /// <param name="LastBytesHex">newest bytes</param>
    /// <param name="SetIndex">index of the set the stream is on, null if none</param>
    /// <param name="Pinned">true if the stream keeps a set of its own</param>
    /// <param name="HandedCount">number of changed values handed to a set</param>
    /// <param name="LongestDelayMs">longest time between a changed value arriving and the set operation completing</param>
    /// <param name="AverageDelayMs">average of that time</param>
    /// <param name="LongestWithoutSetMs">longest time the stream was without a set</param>
    public sealed record AdvertisingStreamInfo(int Index, int ManufacturerId, string LastBytesHex, int? SetIndex, bool Pinned, long HandedCount, double LongestDelayMs, double AverageDelayMs, double LongestWithoutSetMs);

    /// <summary>
    /// Snapshot of the whole shaper.
    /// </summary>
    public sealed record AdvertisingShaperSnapshot(
        int Streams,
        int Sets,
        int? SetLimit,
        bool StartInFlight,
        string Mode,
        bool Overloaded,
        int PinnedStreams,
        AdvertisingShaperSettings Settings,
        AdvertisingShaperCounters Counters,
        AdvertisingShaperTimings Timings,
        IReadOnlyList<AdvertisingStreamInfo> StreamInfos);
}
