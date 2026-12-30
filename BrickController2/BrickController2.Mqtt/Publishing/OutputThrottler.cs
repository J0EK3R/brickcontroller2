// Limits the rate of the channel value messages: at most one message per interval and channel, newest value wins.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Decides when the value of an output channel is sent. Rules per channel (all values are rounded to three decimals,
/// negative zero becomes zero): the first value is sent at once; an unchanged value is dropped; zero and a change of the
/// sign are sent at once ("stopped" and reversals are never delayed); other changes are sent at once when the last message
/// is at least one interval old, otherwise the newest value is held and sent when the interval is over (trailing edge).
/// Thread-safe; the send callback runs under the lock (it only queues), which keeps the order of the messages of a channel.
/// </summary>
public sealed class OutputThrottler : IDisposable
{
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly Action<string, int, float> _send;
    private readonly object _lock = new();
    private readonly Dictionary<(string Group, int Channel), ChannelState> _states = [];
    private bool _disposed;

    /// <summary>
    /// Creates the throttler.
    /// </summary>
    /// <param name="time">Clock and timer source.</param>
    /// <param name="interval">Minimum time between two messages of one channel.</param>
    /// <param name="send">Called with (group, channel, rounded value) when a message is due; must not block.</param>
    public OutputThrottler(TimeProvider time, TimeSpan interval, Action<string, int, float> send)
    {
        _time = time;
        _interval = interval;
        _send = send;
    }

    /// <summary>
    /// Offers a new value of a channel; it is sent now, held, or dropped according to the rules of the class.
    /// </summary>
    /// <param name="group">Group of the channel (the device topic id).</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="value">The requested value.</param>
    public void Offer(string group, int channel, float value)
    {
        var rounded = Round(value);
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var state = GetState(group, channel);
            if (!state.HasSent)
            {
                SendNow(state, rounded);
            }
            else if (rounded == state.LastSent)
            {
                // back at the last sent value: nothing to tell, a held value is obsolete
                state.CancelPending();
            }
            else if (rounded == 0 || (state.LastSent != 0 && Math.Sign(rounded) != Math.Sign(state.LastSent)))
            {
                SendNow(state, rounded);
            }
            else
            {
                var elapsed = _time.GetUtcNow() - state.LastSentAt;
                if (elapsed >= _interval)
                {
                    SendNow(state, rounded);
                }
                else
                {
                    Hold(state, rounded, _interval - elapsed);
                }
            }
        }
    }

    /// <summary>
    /// Sends zero at once for every channel of the group whose last sent value was not zero, and drops held values.
    /// </summary>
    /// <param name="group">Group of the channels (the device topic id).</param>
    public void FlushZeros(string group)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var state in _states.Values)
            {
                if (state.Group != group)
                {
                    continue;
                }

                state.CancelPending();
                if (state.HasSent && state.LastSent != 0)
                {
                    SendNow(state, 0f);
                }
            }
        }
    }

    /// <summary>
    /// Sends a value only when nothing was sent for the channel yet (used for the initial zero of a connected device, which
    /// must never overwrite a real value that was applied first).
    /// </summary>
    /// <param name="group">Group of the channel (the device topic id).</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="value">The value to send.</param>
    public void SendIfNew(string group, int channel, float value)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var state = GetState(group, channel);
            if (!state.HasSent)
            {
                SendNow(state, Round(value));
            }
        }
    }

    /// <summary>
    /// Forgets the channels of a group without sending anything (the device was removed); held values are dropped.
    /// </summary>
    /// <param name="group">Group of the channels (the device topic id).</param>
    public void Remove(string group)
    {
        lock (_lock)
        {
            foreach (var key in _states.Keys.Where(k => k.Group == group).ToList())
            {
                _states[key].CancelPending();
                _states.Remove(key);
            }
        }
    }

    /// <summary>
    /// Forgets everything (after a reconnect: the snapshot replaces what was sent before).
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            foreach (var state in _states.Values)
            {
                state.CancelPending();
            }

            _states.Clear();
        }
    }

    /// <summary>
    /// Records a value that was sent by other means (the snapshot) as the last sent value of a channel.
    /// </summary>
    /// <param name="group">Group of the channel.</param>
    /// <param name="channel">Channel number.</param>
    /// <param name="value">The value that was sent.</param>
    public void RecordSent(string group, int channel, float value)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var state = GetState(group, channel);
            state.CancelPending();
            state.LastSent = Round(value);
            state.HasSent = true;
            state.LastSentAt = _time.GetUtcNow();
        }
    }

    /// <summary>
    /// Cancels all timers; nothing is sent afterwards.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var state in _states.Values)
            {
                state.CancelPending();
            }

            _states.Clear();
        }
    }

    /// <summary>
    /// Rounds to three decimals; negative zero becomes zero.
    /// </summary>
    /// <param name="value">The value.</param>
    public static float Round(float value)
    {
        var rounded = (float)Math.Round((double)value, 3);
        return rounded == 0 ? 0f : rounded;
    }

    // Caller holds the lock.
    private ChannelState GetState(string group, int channel)
    {
        if (!_states.TryGetValue((group, channel), out var state))
        {
            state = new ChannelState(group, channel);
            _states[(group, channel)] = state;
        }

        return state;
    }

    // Sends and starts a new interval; a held value is obsolete. Caller holds the lock.
    private void SendNow(ChannelState state, float value)
    {
        state.CancelPending();
        state.LastSent = value;
        state.HasSent = true;
        state.LastSentAt = _time.GetUtcNow();
        _send(state.Group, state.Channel, value);
    }

    // Keeps the newest value and arms one timer for the end of the interval. Caller holds the lock.
    private void Hold(ChannelState state, float value, TimeSpan remaining)
    {
        state.Pending = value;
        if (state.Timer is not null)
        {
            return;
        }

        var generation = state.Generation;
        state.Timer = _time.CreateTimer(_ => OnTimer(state, generation), null, remaining, Timeout.InfiniteTimeSpan);
    }

    // End of the interval: send the held value if it still differs from the last sent one.
    private void OnTimer(ChannelState state, int generation)
    {
        lock (_lock)
        {
            // a timer that was cancelled while its callback was already queued must do nothing
            if (_disposed || state.Generation != generation)
            {
                return;
            }

            var pending = state.Pending;
            state.CancelPending();
            if (pending is { } value && value != state.LastSent)
            {
                SendNow(state, value);
            }
        }
    }

    /// <summary>
    /// Throttling state of one channel (guarded by the lock of the throttler).
    /// </summary>
    private sealed class ChannelState(string group, int channel)
    {
        public string Group { get; } = group;

        public int Channel { get; } = channel;

        public bool HasSent { get; set; }

        public float LastSent { get; set; }

        public DateTimeOffset LastSentAt { get; set; }

        public float? Pending { get; set; }

        public ITimer? Timer { get; set; }

        // Incremented whenever the pending value is dropped, so a stale timer callback can recognise itself.
        public int Generation { get; private set; }

        public void CancelPending()
        {
            Pending = null;
            Generation++;
            Timer?.Dispose();
            Timer = null;
        }
    }
}
