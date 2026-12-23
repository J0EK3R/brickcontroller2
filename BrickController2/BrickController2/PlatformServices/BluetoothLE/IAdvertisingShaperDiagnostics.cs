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
    /// <param name="UseKick">switch the kick on or off</param>
    /// <param name="MaxSets">upper limit for the number of sets (lowering stops surplus sets, raising allows growth at once)</param>
    /// <param name="DwellMs">dwell in milliseconds</param>
    /// <param name="KickDwellMs">dwell with kick in milliseconds</param>
    /// <param name="RepeatBudgetMs">repeat budget in milliseconds</param>
    /// <param name="ResetCounters">set all counters to zero</param>
    public sealed record AdvertisingShaperChange(bool? UseKick = null, int? MaxSets = null, int? DwellMs = null, int? KickDwellMs = null, int? RepeatBudgetMs = null, bool ResetCounters = false);

    /// <summary>
    /// The tuning values that can change at runtime.
    /// </summary>
    public sealed record AdvertisingShaperSettings(bool UseKick, int MaxSets, int DwellMs, int KickDwellMs, int RepeatBudgetMs, int OverdueAfterMs, int HotWindowMs, int StartTimeoutMs);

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
        long UpdateCallbackTimeouts,
        long KicksDone);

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
        IReadOnlyList<AdvertisingStreamInfo> StreamInfos);
}
