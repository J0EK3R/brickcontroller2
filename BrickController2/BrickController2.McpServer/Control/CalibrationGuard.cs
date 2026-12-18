// Marks devices whose output is being calibrated, so the other control tools keep their hands off.
using System;
using System.Collections.Concurrent;

namespace BrickController2.McpServer.Control;

/// <summary>
/// A tiny per-device "calibration running" set. <c>calibrate_output</c> takes the mark for the duration of the core call;
/// <c>set_output</c>, <c>send_raw</c>, <c>set_device_settings</c> and a second <c>calibrate_output</c> answer
/// <c>device_busy</c> while it is set, so nothing moves the shaft or writes to the device in the middle of a calibration.
/// </summary>
public sealed class CalibrationGuard
{
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a calibration is running on the device.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    public bool IsCalibrating(string deviceId) => _running.ContainsKey(deviceId);

    /// <summary>
    /// Takes the mark.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <returns>A handle that removes the mark when disposed, or null when a calibration already runs on the device.</returns>
    public IDisposable? TryBegin(string deviceId)
        => _running.TryAdd(deviceId, 0) ? new Mark(this, deviceId) : null;

    // Removes the mark exactly once.
    private sealed class Mark(CalibrationGuard owner, string deviceId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner._running.TryRemove(deviceId, out _);
            }
        }
    }
}
