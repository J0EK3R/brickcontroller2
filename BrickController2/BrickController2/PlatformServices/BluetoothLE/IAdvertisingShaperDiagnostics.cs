using System;
using System.Collections.Generic;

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
    }

    /// <summary>
    /// Runtime changes of the shaper; null leaves a value as it is.
    /// </summary>
    /// <param name="MaxSets">upper limit for the number of sets (lowering stops surplus sets, raising allows growth at once)</param>
    /// <param name="DwellMs">dwell in milliseconds</param>
    /// <param name="RepeatBudgetMs">repeat budget in milliseconds</param>
    /// <param name="ResetCounters">set all counters to zero</param>
    /// <param name="MinUpdateIntervalMs">minimum spacing in milliseconds the handlers keep between two updates of a stream</param>
    public sealed record AdvertisingShaperChange(int? MaxSets = null, int? DwellMs = null, int? RepeatBudgetMs = null, bool ResetCounters = false, int? MinUpdateIntervalMs = null);

    /// <summary>
    /// The tuning values that can change at runtime.
    /// </summary>
    public sealed record AdvertisingShaperSettings(int MaxSets, int DwellMs, int RepeatBudgetMs, int OverdueAfterMs, int HotWindowMs, int StartTimeoutMs, int MinUpdateIntervalMs);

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
    public sealed record AdvertisingSlotCallbackInfo(
        AdvertisingCallbackStamp? LastStart,
        AdvertisingCallbackStamp? LastUpdate,
        AdvertisingCallbackStamp? LastStop,
        DateTimeOffset? LastUpdateIssuedAt,
        long UpdatesIssued,
        long CallbacksReceived,
        long CallbacksMissing);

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
