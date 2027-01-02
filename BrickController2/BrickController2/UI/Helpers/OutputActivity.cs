// Tracks how recently and how much a page drove the outputs of its device(s), to decide how long a release has to hold.
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.UI.Helpers
{
    /// <summary>
    /// Remembers the last output change of a page so that closing the page only waits when the hub might still be driving.
    /// </summary>
    /// <remarks>
    /// A hold is needed while a channel is not zero (the hub keeps driving until it receives the zero) and for
    /// <see cref="DeviceRelease.ZeroHold" /> after the last change (the last value may not have been on air yet).
    /// A page that never drove anything, or whose outputs have been zero for a while, is not delayed.
    /// </remarks>
    internal sealed class OutputActivity
    {
        private readonly TimeProvider _time;
        private readonly object _lock = new();
        private readonly Dictionary<int, float> _values = new();
        private long _lastChange;
        private bool _hasChange;
        private bool _unknown;

        /// <summary>
        /// Creates the tracker.
        /// </summary>
        /// <param name="time">Time source (system time when null).</param>
        public OutputActivity(TimeProvider? time = null)
        {
            _time = time ?? TimeProvider.System;
        }

        /// <summary>
        /// Records the value a page wrote to a channel. Only a real change counts.
        /// </summary>
        /// <param name="channel">Channel number.</param>
        /// <param name="value">Value written to the channel.</param>
        public void Note(int channel, float value)
        {
            lock (_lock)
            {
                _values.TryGetValue(channel, out var previous);
                if (previous == value)
                {
                    return;
                }

                _values[channel] = value;
                _lastChange = _time.GetTimestamp();
                _hasChange = true;
            }
        }

        /// <summary>
        /// Records that outputs were driven in a way that cannot be followed value by value (e.g. toggle buttons, sequences):
        /// the page then always holds until <see cref="Reset" />.
        /// </summary>
        public void MarkDriven()
        {
            lock (_lock)
            {
                _unknown = true;
            }
        }

        /// <summary>
        /// Forgets all activity, to be called after the outputs have been zeroed by a release.
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                _values.Clear();
                _hasChange = false;
                _unknown = false;
            }
        }

        /// <summary>
        /// Hold time that a release has to wait for the zero to go on air.
        /// </summary>
        public TimeSpan RemainingHold()
        {
            lock (_lock)
            {
                if (_unknown || _values.Values.Any(v => v != 0f))
                {
                    return DeviceRelease.ZeroHold;
                }

                if (!_hasChange)
                {
                    return TimeSpan.Zero;
                }

                var remaining = DeviceRelease.ZeroHold - _time.GetElapsedTime(_lastChange);
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }
}
