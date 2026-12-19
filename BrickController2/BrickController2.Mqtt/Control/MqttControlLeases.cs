// Pure bookkeeping of the watchdog: which inputs are held, when they were last confirmed, which are blocked after a stop.
using System;
using System.Collections.Generic;
using BrickController2.PlatformServices.InputDevice;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// Identifies one input of the MQTT controller.
/// </summary>
/// <param name="Type">Button or axis.</param>
/// <param name="Code">Input code (the topic segment).</param>
public readonly record struct MqttControlKey(InputDeviceEventType Type, string Code)
{
    /// <inheritdoc />
    public override string ToString() => $"{(Type == InputDeviceEventType.Button ? "button" : "axis")}/{Code}";
}

/// <summary>
/// Outcome of <see cref="MqttControlLeases.Offer"/>.
/// </summary>
public enum MqttLeaseDecision
{
    /// <summary>
    /// The value may be processed; the lease of the input was refreshed or removed.
    /// </summary>
    Accept,

    /// <summary>
    /// The input is blocked until it delivers a neutral value; the message must be dropped.
    /// </summary>
    Blocked,

    /// <summary>
    /// Too many inputs are held; the message must be dropped.
    /// </summary>
    TooManyKeys,
}

/// <summary>
/// A "held" input (button down, axis not zero) is a lease, not a latch: it must be confirmed at least every
/// <see cref="MqttControlOptions.LeaseTimeout"/>. Leases are tracked per input, so a healthy axis cannot keep a dead one alive.
/// After a stop every held input is blocked until it delivers a neutral value, so a publisher that keeps streaming a
/// held value cannot restart the motors. A hold is the third state of an input: a value that BC2 keeps itself until a
/// deadline, so the publisher needs no heartbeat (it only sent the value once, for example Home Assistant). A key is a lease or a
/// hold, never both. Not thread-safe: the owner serialises access. All time comes from a
/// <see cref="TimeProvider"/> so tests use a fake clock.
/// </summary>
public sealed class MqttControlLeases
{
    private readonly TimeProvider _time;
    private readonly Dictionary<MqttControlKey, long> _leases = [];
    private readonly Dictionary<MqttControlKey, long> _holds = [];
    private readonly HashSet<MqttControlKey> _blocked = [];
    private long _sessionBeat;
    private bool _sessionArmed;

    /// <summary>
    /// Creates empty bookkeeping.
    /// </summary>
    /// <param name="time">Source of the timestamps.</param>
    public MqttControlLeases(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>
    /// Number of inputs that are held right now.
    /// </summary>
    public int ActiveCount => _leases.Count + _holds.Count;

    /// <summary>
    /// Number of inputs that are held by a hold deadline (not by a lease) right now.
    /// </summary>
    public int HoldCount => _holds.Count;

    /// <summary>
    /// Number of inputs that wait for a neutral value.
    /// </summary>
    public int BlockedCount => _blocked.Count;

    /// <summary>
    /// Whether the session heartbeat is armed (a publisher sent <c>alive</c>).
    /// </summary>
    public bool SessionArmed => _sessionArmed;

    /// <summary>
    /// Whether an input is blocked until it returns to neutral.
    /// </summary>
    public bool IsBlocked(MqttControlKey key) => _blocked.Contains(key);

    /// <summary>
    /// Registers a valid message of an input. Only accepted messages refresh a lease; dropped messages never do.
    /// </summary>
    /// <param name="key">The input.</param>
    /// <param name="neutral">Whether the value is neutral (button released, axis zero).</param>
    public MqttLeaseDecision Offer(MqttControlKey key, bool neutral)
    {
        if (neutral)
        {
            // a neutral value ends the lease or hold and also frees a blocked input
            _leases.Remove(key);
            _holds.Remove(key);
            _blocked.Remove(key);
            return MqttLeaseDecision.Accept;
        }

        if (_blocked.Contains(key))
        {
            return MqttLeaseDecision.Blocked;
        }

        if (!_leases.ContainsKey(key) && !_holds.ContainsKey(key) && ActiveCount >= MqttControlOptions.MaxLeases)
        {
            return MqttLeaseDecision.TooManyKeys;
        }

        // a plain message replaces a hold by a lease (last writer wins)
        _holds.Remove(key);
        _leases[key] = _time.GetTimestamp();
        return MqttLeaseDecision.Accept;
    }

    /// <summary>
    /// Registers a valid hold message of an input: the value stays valid until the deadline without any repetition.
    /// A new hold replaces an older hold or lease of the input (new deadline, no stacking).
    /// </summary>
    /// <param name="key">The input.</param>
    /// <param name="neutral">Whether the value is neutral; that ends the lease or hold at once (like <see cref="Offer"/>).</param>
    /// <param name="duration">How long to keep the value (already clamped by the caller).</param>
    public MqttLeaseDecision OfferHold(MqttControlKey key, bool neutral, TimeSpan duration)
    {
        if (neutral)
        {
            return Offer(key, neutral: true);
        }

        if (_blocked.Contains(key))
        {
            return MqttLeaseDecision.Blocked;
        }

        if (!_leases.ContainsKey(key) && !_holds.ContainsKey(key) && ActiveCount >= MqttControlOptions.MaxLeases)
        {
            return MqttLeaseDecision.TooManyKeys;
        }

        _leases.Remove(key);
        _holds[key] = _time.GetTimestamp() + (long)(duration.TotalSeconds * _time.TimestampFrequency);
        return MqttLeaseDecision.Accept;
    }

    /// <summary>
    /// Removes and returns the holds whose deadline has been reached. The caller raises a neutral value for each of them
    /// (a normal end, not a stop: other inputs keep running).
    /// </summary>
    public IReadOnlyList<MqttControlKey> TakeExpiredHolds()
    {
        if (_holds.Count == 0)
        {
            return [];
        }

        var now = _time.GetTimestamp();
        var expired = new List<MqttControlKey>();
        foreach (var (key, deadline) in _holds)
        {
            if (now >= deadline)
            {
                expired.Add(key);
            }
        }

        foreach (var key in expired)
        {
            _holds.Remove(key);
        }

        return expired;
    }

    /// <summary>
    /// Time until the nearest hold deadline.
    /// </summary>
    /// <param name="remaining">Time left (zero when already due).</param>
    /// <returns>False when no hold exists.</returns>
    public bool TryGetNextHoldDeadline(out TimeSpan remaining)
    {
        remaining = default;
        if (_holds.Count == 0)
        {
            return false;
        }

        var now = _time.GetTimestamp();
        var nearest = long.MaxValue;
        foreach (var deadline in _holds.Values)
        {
            nearest = Math.Min(nearest, deadline);
        }

        remaining = nearest <= now ? TimeSpan.Zero : _time.GetElapsedTime(now, nearest);
        return true;
    }

    /// <summary>
    /// Finds a held input that was not confirmed within the timeout.
    /// </summary>
    /// <param name="key">The expired input.</param>
    /// <returns>True when one expired.</returns>
    public bool TryFindExpired(out MqttControlKey key)
    {
        var now = _time.GetTimestamp();
        foreach (var (candidate, seen) in _leases)
        {
            if (_time.GetElapsedTime(seen, now) > MqttControlOptions.LeaseTimeout)
            {
                key = candidate;
                return true;
            }
        }

        key = default;
        return false;
    }

    /// <summary>
    /// Whether the armed session heartbeat was silent for longer than the timeout.
    /// </summary>
    public bool SessionExpired()
        => _sessionArmed && _time.GetElapsedTime(_sessionBeat, _time.GetTimestamp()) > MqttControlOptions.LeaseTimeout;

    /// <summary>
    /// A heartbeat arrived: arms the session lease or refreshes it.
    /// </summary>
    public void BeatSession()
    {
        _sessionArmed = true;
        _sessionBeat = _time.GetTimestamp();
    }

    /// <summary>
    /// Disarms the session heartbeat (the publisher said goodbye, or a stop happened).
    /// </summary>
    public void DisarmSession() => _sessionArmed = false;

    /// <summary>
    /// A stop happened: every held input becomes blocked until it returns to neutral, all leases and the heartbeat end.
    /// </summary>
    /// <returns>The inputs that were held.</returns>
    public IReadOnlyList<MqttControlKey> BlockAndClear()
    {
        var held = new List<MqttControlKey>(_leases.Keys);
        held.AddRange(_holds.Keys);
        foreach (var key in held)
        {
            if (_blocked.Count < MqttControlOptions.MaxBlocked)
            {
                _blocked.Add(key);
            }
        }

        _leases.Clear();
        _holds.Clear();
        _sessionArmed = false;
        return held;
    }

    /// <summary>
    /// Forgets everything (a new session starts).
    /// </summary>
    public void Reset()
    {
        _leases.Clear();
        _holds.Clear();
        _blocked.Clear();
        _sessionArmed = false;
    }
}
