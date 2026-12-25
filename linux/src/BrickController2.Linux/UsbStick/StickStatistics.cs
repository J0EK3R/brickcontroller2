// StickStatistics: host side counters and latency figures of the traffic to the stick (for the MCP tool usb_stick_stats).
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Min / average / max / 95th percentile of a series of measurements.
/// </summary>
/// <param name="Count">Number of measurements (all since the last reset).</param>
/// <param name="Min">Smallest value.</param>
/// <param name="Avg">Mean.</param>
/// <param name="Max">Largest value.</param>
/// <param name="P95">95th percentile of the most recent measurements (see <see cref="StickStatistics.WindowSize"/>).</param>
public sealed record StickSeries(long Count, double Min, double Avg, double Max, double P95);

/// <summary>
/// One consistent copy of all statistics.
/// </summary>
/// <param name="Since">When the counters were last reset.</param>
/// <param name="StartCalls">SET_START round trips that were answered.</param>
/// <param name="UpdateCalls">SET_UPDATE round trips that were answered.</param>
/// <param name="Failed">Requests that failed (no answer, transport error, error status).</param>
/// <param name="Reconnects">How often the stick came back after it was lost.</param>
/// <param name="Losses">How often the stick was lost (unplugged, no answer).</param>
/// <param name="RoundTripMs">Time from sending a SET_START / SET_UPDATE until its ACK, in milliseconds (host clock).</param>
/// <param name="ProcessingUs">SET_UPDATE processing time reported by the stick (ACK extra), in microseconds; only filled by the test advertiser.</param>
/// <param name="LastParseErrors">Parse error counter of the stick at the last sample (PONG).</param>
/// <param name="LastUptimeMs">Uptime of the stick at the last sample (PONG).</param>
/// <param name="LastActiveMask">Running sets at the last sample (PONG).</param>
public sealed record StickStatisticsSnapshot(
    DateTimeOffset Since,
    long StartCalls,
    long UpdateCalls,
    long Failed,
    long Reconnects,
    long Losses,
    StickSeries RoundTripMs,
    StickSeries ProcessingUs,
    int? LastParseErrors,
    long? LastUptimeMs,
    int? LastActiveMask);

/// <summary>
/// Thread-safe collector. Only host side figures are kept here; what the firmware counts itself (protocol 1.2 GET_STATS) is
/// read separately. Latencies keep the most recent <see cref="WindowSize"/> values for the percentile.
/// </summary>
public sealed class StickStatistics
{
    /// <summary>
    /// Number of recent measurements the percentile is computed from.
    /// </summary>
    public const int WindowSize = 512;

    private readonly object _lock = new();
    private readonly Series _roundTrip = new();
    private readonly Series _processing = new();
    private DateTimeOffset _since = DateTimeOffset.UtcNow;
    private long _starts;
    private long _updates;
    private long _failed;
    private long _reconnects;
    private long _losses;
    private int? _parseErrors;
    private long? _uptime;
    private int? _activeMask;

    /// <summary>
    /// Records an answered SET_START / SET_UPDATE.
    /// </summary>
    /// <param name="isStart">True for SET_START, false for SET_UPDATE.</param>
    /// <param name="roundTrip">Time until the ACK.</param>
    public void RecordRequest(bool isStart, TimeSpan roundTrip)
    {
        lock (_lock)
        {
            if (isStart)
            {
                _starts++;
            }
            else
            {
                _updates++;
            }

            _roundTrip.Add(roundTrip.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Records the processing time the stick reported for a SET_UPDATE.
    /// </summary>
    /// <param name="microseconds">The ACK extra.</param>
    public void RecordProcessing(uint microseconds)
    {
        lock (_lock)
        {
            _processing.Add(microseconds);
        }
    }

    /// <summary>
    /// Counts a failed request.
    /// </summary>
    public void RecordFailure()
    {
        lock (_lock)
        {
            _failed++;
        }
    }

    /// <summary>
    /// Counts a loss of the stick.
    /// </summary>
    public void RecordLoss()
    {
        lock (_lock)
        {
            _losses++;
        }
    }

    /// <summary>
    /// Counts a return of the stick after a loss.
    /// </summary>
    public void RecordReconnect()
    {
        lock (_lock)
        {
            _reconnects++;
        }
    }

    /// <summary>
    /// Stores what a PING / GET_STATUS answer (PONG) said about the stick.
    /// </summary>
    public void RecordSample(int parseErrors, long uptimeMs, int activeMask)
    {
        lock (_lock)
        {
            _parseErrors = parseErrors;
            _uptime = uptimeMs;
            _activeMask = activeMask;
        }
    }

    /// <summary>
    /// A consistent copy of the figures.
    /// </summary>
    /// <param name="reset">True to start counting from zero afterwards.</param>
    public StickStatisticsSnapshot Snapshot(bool reset = false)
    {
        lock (_lock)
        {
            var snapshot = new StickStatisticsSnapshot(_since, _starts, _updates, _failed, _reconnects, _losses,
                _roundTrip.Summary(), _processing.Summary(), _parseErrors, _uptime, _activeMask);
            if (reset)
            {
                _since = DateTimeOffset.UtcNow;
                _starts = _updates = _failed = _reconnects = _losses = 0;
                _roundTrip.Clear();
                _processing.Clear();
            }

            return snapshot;
        }
    }

    /// <summary>
    /// A series of values with exact count / min / mean / max and a window of recent values for the percentile.
    /// </summary>
    private sealed class Series
    {
        private readonly Queue<double> _recent = new();
        private long _count;
        private double _sum;
        private double _min = double.MaxValue;
        private double _max = double.MinValue;

        public void Add(double value)
        {
            _count++;
            _sum += value;
            _min = Math.Min(_min, value);
            _max = Math.Max(_max, value);
            _recent.Enqueue(value);
            if (_recent.Count > WindowSize)
            {
                _recent.Dequeue();
            }
        }

        public void Clear()
        {
            _recent.Clear();
            _count = 0;
            _sum = 0;
            _min = double.MaxValue;
            _max = double.MinValue;
        }

        public StickSeries Summary()
        {
            if (_count == 0)
            {
                return new StickSeries(0, 0, 0, 0, 0);
            }

            var sorted = _recent.OrderBy(v => v).ToArray();
            var p95 = sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
            return new StickSeries(_count, _min, _sum / _count, _max, p95);
        }
    }
}
