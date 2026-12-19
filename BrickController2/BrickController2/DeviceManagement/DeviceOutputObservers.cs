using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace BrickController2.DeviceManagement
{
    /// <summary>
    /// Static registry of <see cref="IDeviceOutputObserver"/>s and the last known output values of the devices.
    /// Values are only tracked while at least one observer is registered; without observers
    /// <see cref="Publish"/> does nothing and does not allocate.
    /// </summary>
    public static class DeviceOutputObservers
    {
        /// <summary>
        /// Last values of the channels of one device, guarded by <see cref="Gate"/>.
        /// </summary>
        private sealed class OutputState
        {
            public readonly object Gate = new();
            public readonly Dictionary<int, float> Values = new();
        }

        private static readonly IDeviceOutputObserver[] NoObservers = Array.Empty<IDeviceOutputObserver>();

        // guards changes of the observer list; readers use the volatile array without locking (copy-on-write)
        private static readonly object RegistryLock = new();
        private static volatile IDeviceOutputObserver[] _observers = NoObservers;

        // devices stay collectable: the table does not keep them alive
        private static readonly ConditionalWeakTable<Device, OutputState> States = new();

        /// <summary>
        /// True while at least one observer is registered.
        /// </summary>
        public static bool HasObservers => _observers.Length > 0;

        /// <summary>
        /// Registers an observer. Dispose the returned object to remove it again (idempotent).
        /// </summary>
        /// <param name="observer">The observer to register.</param>
        /// <returns>The registration.</returns>
        public static IDisposable Add(IDeviceOutputObserver observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            lock (RegistryLock)
            {
                if (_observers.Length == 0)
                {
                    // drop values a racing Publish may have stored after the last observer was removed
                    States.Clear();
                }

                var copy = new IDeviceOutputObserver[_observers.Length + 1];
                _observers.CopyTo(copy, 0);
                copy[^1] = observer;
                _observers = copy;
            }
            return new Registration(observer);
        }

        /// <summary>
        /// Gets the last output value that was reported for a channel.
        /// </summary>
        /// <param name="device">The device.</param>
        /// <param name="channel">The channel of the device.</param>
        /// <param name="value">The last value when the method returns true.</param>
        /// <returns>True if a value is known.</returns>
        public static bool TryGetLastValue(Device device, int channel, out float value)
        {
            value = 0;
            if (!States.TryGetValue(device, out var state))
            {
                return false;
            }
            lock (state.Gate)
            {
                return state.Values.TryGetValue(channel, out value);
            }
        }

        /// <summary>
        /// Gets a snapshot (copy) of the last reported output values of all channels of a device.
        /// </summary>
        /// <param name="device">The device.</param>
        /// <returns>Channel to value; empty if nothing is known.</returns>
        public static IReadOnlyDictionary<int, float> GetLastValues(Device device)
        {
            if (!States.TryGetValue(device, out var state))
            {
                return new Dictionary<int, float>();
            }
            lock (state.Gate)
            {
                return new Dictionary<int, float>(state.Values);
            }
        }

        /// <summary>
        /// Drops the stored values of a device (e.g. because it lost its outputs when it disconnected),
        /// so that the next value of a channel is reported again even if it equals the old one.
        /// Observers are not notified.
        /// </summary>
        /// <param name="device">The device.</param>
        public static void Forget(Device device)
        {
            if (States.TryGetValue(device, out var state))
            {
                lock (state.Gate)
                {
                    state.Values.Clear();
                }
            }
        }

        /// <summary>
        /// Reports an applied output value: stores it and notifies the observers if it differs from the last one.
        /// Does nothing (and does not allocate) while no observer is registered.
        /// </summary>
        /// <param name="device">The device the value was applied to.</param>
        /// <param name="channel">The channel of the device.</param>
        /// <param name="value">The requested value; NaN is treated as 0 and the value is clamped to [-1, 1].</param>
        internal static void Publish(Device device, int channel, float value)
        {
            var observers = _observers;
            if (observers.Length == 0)
            {
                return;
            }

            if (float.IsNaN(value))
            {
                value = 0;
            }
            value = Math.Clamp(value, -1f, 1f);

            var state = States.GetOrCreateValue(device);

            // change detection, store update and notification under one lock: observers see the
            // values of a channel in the order they were applied (a final 0 is never overtaken)
            lock (state.Gate)
            {
                if (state.Values.TryGetValue(channel, out var old) && old == value)
                {
                    return;
                }
                state.Values[channel] = value;

                foreach (var observer in observers)
                {
                    try
                    {
                        observer.OnOutputChanged(device, channel, value);
                    }
                    catch
                    {
                        // an observer must never break the output path or the other observers
                    }
                }
            }
        }

        /// <summary>
        /// Removes an observer; the last removal also clears the stored values.
        /// </summary>
        private static void Remove(IDeviceOutputObserver observer)
        {
            lock (RegistryLock)
            {
                var index = Array.IndexOf(_observers, observer);
                if (index < 0)
                {
                    return;
                }

                if (_observers.Length == 1)
                {
                    _observers = NoObservers;
                    // values are only kept while somebody listens
                    States.Clear();
                    return;
                }

                var copy = new IDeviceOutputObserver[_observers.Length - 1];
                Array.Copy(_observers, 0, copy, 0, index);
                Array.Copy(_observers, index + 1, copy, index, copy.Length - index);
                _observers = copy;
            }
        }

        /// <summary>
        /// Handle returned by <see cref="Add"/>; disposing removes the observer once.
        /// </summary>
        private sealed class Registration : IDisposable
        {
            private IDeviceOutputObserver? _observer;

            public Registration(IDeviceOutputObserver observer) => _observer = observer;

            public void Dispose()
            {
                var observer = System.Threading.Interlocked.Exchange(ref _observer, null);
                if (observer is not null)
                {
                    Remove(observer);
                }
            }
        }
    }
}
