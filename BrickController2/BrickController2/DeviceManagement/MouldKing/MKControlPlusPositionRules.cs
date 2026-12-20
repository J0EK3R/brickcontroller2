// Pure state machine for the position (servo) rules of the MKH6.0 hub firmware, see MKControlPlusPositionRules.
// No BLE and no waiting in here: the caller asks, writes and reports what it wrote, so everything is unit-testable
// with a fake clock.

using System;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// Remembers what the hub firmware "knows" about position moves, so that <see cref="MKControlPlusBase"/> can obey
/// the rules found by the bench analysis (tasks 141/145) on the last port (port F of the MKH6.0):
/// <list type="number">
/// <item>
/// <description>
/// The last port executes a position target (T3) only if it is higher than the last target sent to it (by more than
/// about 1.4 degrees). A lower or equal target is dropped silently, but becomes the new reference. The cure is a
/// pre-telegram with the target minus 5 degrees (dropped, lowers the reference), followed by the real target
/// (see <see cref="NeedsPreTelegram"/> and <see cref="PreTarget"/>).
/// </description>
/// </item>
/// <item>
/// <description>
/// Any speed message (T4) cancels a running position move and resets the reference of the last port to the current
/// position, so the reference is unknown afterwards (see <see cref="NoteFourWritten"/>). A speed message must
/// therefore wait while a move runs (see <see cref="ShouldDeferFour"/>).
/// </description>
/// </item>
/// <item>
/// <description>
/// A second T3 within about 120 ms of the first one prevents the first from becoming the reference. Two T3 are
/// therefore kept at least <see cref="MinThreeGap"/> apart, and the real target at least
/// <see cref="PreTelegramGap"/> after its pre-telegram (see <see cref="ThreeGapRemaining"/>).
/// </description>
/// </item>
/// </list>
/// The hub does not report "move finished" (the answer T027300W only means "processed"), so "a move is running" is
/// an estimate, see <see cref="EstimateMoveDuration"/>. All members are thread safe.
/// </summary>
internal sealed class MKControlPlusPositionRules
{
    /// <summary>
    /// Minimum time between two T3 messages (bench: 8 of 8 worked at 200 ms or more, 7 of 9 failed at 120 ms or less).
    /// </summary>
    internal static readonly TimeSpan MinThreeGap = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Minimum time between the pre-telegram and the real target (bench 2026-12-20, finding B). The hub processes a
    /// dropped pre-telegram for a while; a real target that arrives earlier replaces it and is then dropped as well.
    /// With the pre-telegram sent at full speed (see <see cref="MKControlPlusBase"/>) the processing takes at most about
    /// 0.45 s for the whole range of +-90 degrees, so 500 ms is safe (bench: 8 of 8 worked at 500 ms or more with a
    /// 175 degree pre-telegram distance, 1 of 3 at 115 ms). The answer T027300W does NOT shorten this gap, because
    /// another port in the same telegram makes it arrive early.
    /// </summary>
    internal static readonly TimeSpan PreTelegramGap = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// A target must be higher than the reference by this many degrees to be executed (bench: 2145 units = 1.30 degrees
    /// were ignored, 2310 units = 1.40 degrees were accepted at 1650 units per degree).
    /// </summary>
    internal const double MarginDegrees = 1.4;

    /// <summary>
    /// The pre-telegram targets this many degrees below the real target, which is far more than the margin.
    /// </summary>
    internal const double PreTargetDegrees = 5.0;

    /// <summary>
    /// Longest time a speed message may be held back because of a running move (also the longest estimated move).
    /// </summary>
    internal static readonly TimeSpan MaxFourDeferral = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Time every move needs at least (start of the motor, answer of the hub), see <see cref="EstimateMoveDuration"/>.
    /// </summary>
    internal static readonly TimeSpan MoveBaseDuration = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Conservative angular speed of a move at full move speed (1.0) in degrees per second.
    /// Source: run.log of task 141 (MKH6.0, XL motor, 1650 units per degree): 27 degrees at the maximum speed and 33 degrees
    /// at speed 0x4FFF (0.62) were finished within 1.4 s and 1.5 s of the poll that started them, so the real speed is
    /// at least 25 degrees per second at 0.62, i.e. about 40 degrees per second at full speed; the value is not larger
    /// to stay on the safe side (a move that is estimated too short would be cancelled by a speed message).
    /// </summary>
    internal const double FullSpeedDegreesPerSecond = 40.0;

    /// <summary>
    /// The estimate assumes at least this move speed (a very low setting would otherwise give absurdly long times).
    /// </summary>
    internal const float MinEstimatedSpeed = 0.1f;

    /// <summary>
    /// Clock of all time stamps.
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary>
    /// Index of the port with the "higher than the last target" rule.
    /// </summary>
    private readonly int _referenceChannel;

    /// <summary>
    /// Guards all state (several threads write messages: output loop, calibration, connect setup).
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// Last target that was sent to each channel (null = never), used to estimate the distance of the next move.
    /// </summary>
    private readonly int?[] _lastTargets;

    /// <summary>
    /// Reference of the last port as the hub knows it, valid only if <see cref="_referenceKnown"/>.
    /// </summary>
    private int _reference;

    /// <summary>
    /// False after connect and after every speed message: the hub reference is then the (unknown) current position.
    /// </summary>
    private bool _referenceKnown;

    /// <summary>
    /// Time stamp of the last T3 that was written (null = none), see <see cref="ThreeGapRemaining"/>.
    /// </summary>
    private long? _lastThreeTimestamp;

    /// <summary>
    /// Gap that has to pass after the last T3: <see cref="PreTelegramGap"/> after a pre-telegram, otherwise
    /// <see cref="MinThreeGap"/>.
    /// </summary>
    private TimeSpan _lastThreeGap = MinThreeGap;

    /// <summary>
    /// Time stamp until which the last move is estimated to run (null = no move).
    /// </summary>
    private long? _runningUntilTimestamp;

    /// <summary>
    /// Time stamp when a speed message was held back for the first time (null = nothing is held back).
    /// </summary>
    private long? _deferredSinceTimestamp;

    /// <summary>
    /// Creates the state machine in the "nothing known" state.
    /// </summary>
    /// <param name="time">Clock, replaced by a manual one in tests.</param>
    /// <param name="channelCount">Number of ports of the hub.</param>
    /// <param name="referenceChannel">Index of the port that has the "higher than the last target" rule (the last port).</param>
    public MKControlPlusPositionRules(TimeProvider time, int channelCount, int referenceChannel)
    {
        _time = time;
        _referenceChannel = referenceChannel;
        _lastTargets = new int?[channelCount];
    }

    /// <summary>
    /// Forgets everything (new connection, or after the disconnect): the hub state is unknown again.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_lastTargets);
            _referenceKnown = false;
            _lastThreeTimestamp = null;
            _lastThreeGap = MinThreeGap;
            _runningUntilTimestamp = null;
            _deferredSinceTimestamp = null;
        }
    }

    /// <summary>
    /// True if the position message needs a pre-telegram first: the last port has a target and that target is not
    /// certainly higher than the reference of the hub (reference unknown, lower, or within the margin above it).
    /// An unchanged target (equal to the reference) needs none, it is only sent again together with a change on
    /// another port and the shaft is already there.
    /// </summary>
    /// <param name="targets">Target per channel in counter units, null = idle channel.</param>
    /// <param name="unitsPerDegree">Counter units per degree of the motor on the last port.</param>
    public bool NeedsPreTelegram(int?[] targets, double unitsPerDegree)
    {
        if (targets[_referenceChannel] is not int target)
        {
            // idle: the hub ignores the field and keeps its reference
            return false;
        }

        lock (_lock)
        {
            if (!_referenceKnown)
            {
                return true;
            }

            if (target == _reference)
            {
                return false;
            }

            return target <= _reference + (int)Math.Round(MarginDegrees * unitsPerDegree);
        }
    }

    /// <summary>
    /// Target of the pre-telegram: <see cref="PreTargetDegrees"/> below the real target.
    /// </summary>
    /// <param name="target">The real target of the last port in counter units.</param>
    /// <param name="unitsPerDegree">Counter units per degree of the motor on the last port.</param>
    public static int PreTarget(int target, double unitsPerDegree)
        => target - (int)Math.Round(PreTargetDegrees * unitsPerDegree);

    /// <summary>
    /// Reports a position message that was SUCCESSFULLY written. A real telegram makes its last-port target the new
    /// reference, remembers the targets and starts the "move is running" estimate. A pre-telegram only moves the
    /// reference (the hub drops it), it does not move anything.
    /// </summary>
    /// <param name="targets">Target per channel in counter units, null = idle channel.</param>
    /// <param name="isPreTelegram">True for the pre-telegram.</param>
    /// <param name="unitsPerDegree">Counter units per degree for each channel.</param>
    /// <param name="speed">Move speed 0..1 of the telegram.</param>
    public void NoteThreeWritten(int?[] targets, bool isPreTelegram, Func<int, double> unitsPerDegree, float speed)
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            _lastThreeTimestamp = now;

            // the real target has to keep away from the pre-telegram longer than from an ordinary T3
            _lastThreeGap = isPreTelegram ? PreTelegramGap : MinThreeGap;

            if (targets[_referenceChannel] is int referenceTarget)
            {
                // the hub stores the target as reference, even if it did not execute it
                _reference = referenceTarget;
                _referenceKnown = true;
            }

            if (isPreTelegram)
            {
                return;
            }

            var longest = TimeSpan.Zero;
            for (int channel = 0; channel < targets.Length; channel++)
            {
                if (targets[channel] is not int target)
                {
                    continue;
                }

                // distance from the last target (unknown = worst case), idle channels do not move
                var duration = _lastTargets[channel] is int last
                    ? EstimateMoveDuration(Math.Abs((long)target - last), unitsPerDegree(channel), speed)
                    : MaxFourDeferral;
                _lastTargets[channel] = target;

                if (duration > longest)
                {
                    longest = duration;
                }
            }

            var until = now + (long)(longest.TotalSeconds * _time.TimestampFrequency);

            // a shorter move after a longer one does not shorten the running state
            if (_runningUntilTimestamp is not long running || until > running)
            {
                _runningUntilTimestamp = until;
            }
        }
    }

    /// <summary>
    /// Reports a speed message (T4) that was written: it cancelled every running move and the hub reference of the
    /// last port is the current position now, which is unknown to us.
    /// </summary>
    public void NoteFourWritten()
    {
        lock (_lock)
        {
            _referenceKnown = false;
            _runningUntilTimestamp = null;
            _deferredSinceTimestamp = null;
        }
    }

    /// <summary>
    /// Reports that no speed message waits any more although one was held back before (its value was superseded, for
    /// example the lease of a motor ended inside the deferral). The deferral window of that message must not count
    /// for the next one: otherwise the next move would look as if its 3 s limit were already used up and the next
    /// speed message would cancel it (bench finding C).
    /// </summary>
    public void NoteDeferralAbandoned()
    {
        lock (_lock)
        {
            _deferredSinceTimestamp = null;
        }
    }

    /// <summary>
    /// True while the last position move is estimated to still run.
    /// </summary>
    public bool IsMoveRunning
    {
        get
        {
            lock (_lock)
            {
                return _runningUntilTimestamp is long until && _time.GetTimestamp() < until;
            }
        }
    }

    /// <summary>
    /// True if a speed message that wants to be written now has to wait because a move is running. A message is
    /// held back for at most <see cref="MaxFourDeferral"/> (counted from the first time it was held back), then it
    /// is let through and cancels the move: a motor on another port must not wait forever behind a servo.
    /// Call it only when a speed message is really about to be written.
    /// </summary>
    public bool ShouldDeferFour()
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            if (_runningUntilTimestamp is not long until || now >= until)
            {
                _deferredSinceTimestamp = null;
                return false;
            }

            _deferredSinceTimestamp ??= now;
            return _time.GetElapsedTime(_deferredSinceTimestamp.Value, now) < MaxFourDeferral;
        }
    }

    /// <summary>
    /// Time that is still missing until the next T3 may be written (zero if it may be written now): the gap is
    /// <see cref="PreTelegramGap"/> after a pre-telegram and <see cref="MinThreeGap"/> after any other T3.
    /// </summary>
    public TimeSpan ThreeGapRemaining()
    {
        lock (_lock)
        {
            if (_lastThreeTimestamp is not long last)
            {
                return TimeSpan.Zero;
            }

            var remaining = _lastThreeGap - _time.GetElapsedTime(last);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Estimated duration of a move: <see cref="MoveBaseDuration"/> plus distance divided by
    /// <see cref="FullSpeedDegreesPerSecond"/> times the move speed, at most <see cref="MaxFourDeferral"/>.
    /// </summary>
    /// <param name="deltaUnits">Distance in counter units.</param>
    /// <param name="unitsPerDegree">Counter units per degree of the motor.</param>
    /// <param name="speed">Move speed 0..1.</param>
    public static TimeSpan EstimateMoveDuration(long deltaUnits, double unitsPerDegree, float speed)
    {
        // a target that did not change does not move the motor
        if (deltaUnits == 0)
        {
            return TimeSpan.Zero;
        }

        var degrees = Math.Abs(deltaUnits) / unitsPerDegree;
        var degreesPerSecond = FullSpeedDegreesPerSecond * Math.Max(speed, MinEstimatedSpeed);
        var duration = MoveBaseDuration + TimeSpan.FromSeconds(degrees / degreesPerSecond);
        return duration > MaxFourDeferral ? MaxFourDeferral : duration;
    }
}
