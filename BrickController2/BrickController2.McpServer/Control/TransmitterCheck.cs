// Warning text for tools that hand telegrams to the Bluetooth stack while Bluetooth is not usable.
using System;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Tells <c>set_output</c> and <c>get_ble_traffic</c> whether the app knows that telegrams cannot leave the device.
/// The only thing the app knows is <see cref="IDeviceManager.IsBluetoothOnAsync"/>: false means Bluetooth is off or not
/// available (on Windows: no radio that is on and no usable advertiser stick). The check cannot see whether the operating
/// system radio really sends an advertisement, so a missing warning is no proof that a telegram was sent. An unknown state
/// (the check throws or does not answer in time) gives no warning.
/// The answer is cached for <see cref="CacheTime"/> and the first uncached call can wait up to <see cref="DefaultBudget"/> for a slow check:
/// the tool then answers with the last known state while the check finishes in the background.
/// </summary>
public sealed class TransmitterCheck
{
    /// <summary>
    /// How long a result is reused (<c>set_output</c> runs up to 20 times per second and device).
    /// </summary>
    public static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The most a tool waits for a check that is not cached (real time).
    /// </summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(250);

    private readonly IDeviceManager _devices;
    private readonly TimeProvider _time;
    private readonly TimeSpan _budget;
    private readonly object _lock = new();
    private string? _warning;
    private DateTimeOffset _validUntil = DateTimeOffset.MinValue;
    private Task? _refresh;

    /// <summary>
    /// Creates the check.
    /// </summary>
    /// <param name="devices">Source of the Bluetooth state.</param>
    /// <param name="time">Clock of the cache.</param>
    public TransmitterCheck(IDeviceManager devices, TimeProvider time)
        : this(devices, time, DefaultBudget)
    {
    }

    /// <summary>
    /// Creates the check with a given waiting budget (tests).
    /// </summary>
    /// <param name="devices">Source of the Bluetooth state.</param>
    /// <param name="time">Clock of the cache.</param>
    /// <param name="budget">The most a caller waits for an uncached check.</param>
    public TransmitterCheck(IDeviceManager devices, TimeProvider time, TimeSpan budget)
    {
        _devices = devices;
        _time = time;
        _budget = budget;
    }

    /// <summary>
    /// The warning text, or null when Bluetooth is usable or its state is unknown.
    /// </summary>
    public async Task<string?> GetWarningAsync()
    {
        Task refresh;
        lock (_lock)
        {
            if (_time.GetUtcNow() < _validUntil)
            {
                return _warning;
            }

            // One check at a time: callers during a running check share it.
            refresh = _refresh is { IsCompleted: false } running ? running : _refresh = RefreshAsync();
        }

        // A slow check is not awaited to the end: the caller gets the last known state and the cache fills up later.
        await Task.WhenAny(refresh, Task.Delay(_budget));
        lock (_lock)
        {
            return _warning;
        }
    }

    // Asks the device manager once and stores the answer; every failure means "unknown" (no warning).
    private async Task RefreshAsync()
    {
        string? warning = null;
        try
        {
            if (!await _devices.IsBluetoothOnAsync().ConfigureAwait(false))
            {
                warning = "bluetooth_unavailable: Bluetooth is off or not available (on Windows: no radio that is on and no usable advertiser stick); "
                    + "telegrams are recorded here but may not leave the device.";
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The state is unknown: no warning, and the next call after the cache time asks again.
        }

        lock (_lock)
        {
            _warning = warning;
            _validUntil = _time.GetUtcNow() + CacheTime;
        }
    }
}
