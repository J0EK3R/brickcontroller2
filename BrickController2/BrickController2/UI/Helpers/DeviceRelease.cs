// Helpers used by the pages that drive a device (device page, channel setup page, player page) to release it safely:
// every output channel is set to zero first and an advertising device is disconnected only after the zero had time to go on air.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;

namespace BrickController2.UI.Helpers
{
    /// <summary>
    /// Releases devices when a page is closed.
    /// </summary>
    /// <remarks>
    /// An advertising device keeps its output state in a telegram buffer that is handed to the advertiser by a periodic output loop.
    /// Disconnecting it stops that loop at once, so a zero written just before the disconnect never reaches the hub and the hub keeps
    /// its last driving value. Therefore the zero is written first, the device stays connected for a short bounded hold and is
    /// disconnected afterwards. Devices that were not driven recently are not delayed.
    /// </remarks>
    internal static class DeviceRelease
    {
        /// <summary>
        /// Time a zero needs to go on air (output loop pickup + advertising interval).
        /// </summary>
        public static readonly TimeSpan ZeroHold = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Upper bound of the hold, whatever the caller asks for.
        /// </summary>
        public static readonly TimeSpan MaxHold = TimeSpan.FromMilliseconds(1000);

        // releases in flight, so that a page that is opened again can wait for them (see WaitPendingReleaseAsync)
        private static readonly Dictionary<Device, Task> _pendingReleases = new();
        private static readonly object _pendingLock = new();

        /// <summary>
        /// Sets all channels of the device to zero, holds an advertising device for <paramref name="remainingHold" /> and disconnects it.
        /// </summary>
        /// <param name="device">Device to release.</param>
        /// <param name="remainingHold">Hold time still needed for the zero to go on air (zero for an idle device).</param>
        /// <param name="time">Time source of the hold (system time when null).</param>
        public static Task ZeroAndDisconnectAsync(Device device, TimeSpan remainingHold, TimeProvider? time = null)
            => ZeroAndDisconnectAsync([device], remainingHold, time);

        /// <summary>
        /// Same as the single device overload, but with ONE hold in total for all devices and a parallel disconnect.
        /// </summary>
        /// <param name="devices">Devices to release.</param>
        /// <param name="remainingHold">Hold time still needed for the zero to go on air (zero for idle devices).</param>
        /// <param name="time">Time source of the hold (system time when null).</param>
        public static async Task ZeroAndDisconnectAsync(IReadOnlyCollection<Device> devices, TimeSpan remainingHold, TimeProvider? time = null)
        {
            var completion = new TaskCompletionSource();
            RegisterPending(devices, completion.Task);
            try
            {
                // 1. zero everything that is connected
                foreach (var device in devices.Where(IsConnectedWithOutputs))
                {
                    ZeroAllChannels(device);
                }

                // 2. let the zero go on air (advertising devices only, they are still connected here)
                var hold = remainingHold < MaxHold ? remainingHold : MaxHold;
                if (hold > TimeSpan.Zero && devices.Any(d => d is BluetoothAdvertisingDevice && d.DeviceState == DeviceState.Connected))
                {
                    await Task.Delay(hold, time ?? TimeProvider.System);
                }
            }
            finally
            {
                // 3. disconnect in any case, also when the zero or the hold failed
                try
                {
                    await Task.WhenAll(devices.Select(d => d.DisconnectAsync()));
                }
                finally
                {
                    UnregisterPending(devices, completion.Task);
                    completion.SetResult();
                }
            }
        }

        /// <summary>
        /// Waits until a release that is in flight for the device has finished (returns at once when none is).
        /// A page that connects a device must call this first, otherwise the release of the page that was just closed
        /// would disconnect the device under the new page.
        /// </summary>
        /// <param name="device">Device that is about to be connected.</param>
        public static Task WaitPendingReleaseAsync(Device device)
        {
            lock (_pendingLock)
            {
                return _pendingReleases.TryGetValue(device, out var pending) ? pending : Task.CompletedTask;
            }
        }

        /// <summary>
        /// Same as <see cref="WaitPendingReleaseAsync(Device)" /> for several devices.
        /// </summary>
        /// <param name="devices">Devices that are about to be connected.</param>
        public static Task WaitPendingReleasesAsync(IEnumerable<Device> devices)
            => Task.WhenAll(devices.Select(WaitPendingReleaseAsync));

        private static bool IsConnectedWithOutputs(Device device)
            => device.DeviceState == DeviceState.Connected && device.HasOutputChannel;

        /// <summary>
        /// Writes zero to every channel. A failing channel must not prevent the other channels or the disconnect.
        /// </summary>
        private static void ZeroAllChannels(Device device)
        {
            for (var channel = 0; channel < device.NumberOfChannels; channel++)
            {
                try
                {
                    device.SetOutput(channel, 0f);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to zero channel {channel} of {device.Name}: {ex.Message}");
                }
            }
        }

        private static void RegisterPending(IEnumerable<Device> devices, Task release)
        {
            lock (_pendingLock)
            {
                foreach (var device in devices)
                {
                    _pendingReleases[device] = release;
                }
            }
        }

        private static void UnregisterPending(IEnumerable<Device> devices, Task release)
        {
            lock (_pendingLock)
            {
                foreach (var device in devices)
                {
                    // a newer release of the same device may have replaced the entry, leave that one alone
                    if (_pendingReleases.TryGetValue(device, out var current) && current == release)
                    {
                        _pendingReleases.Remove(device);
                    }
                }
            }
        }
    }
}
