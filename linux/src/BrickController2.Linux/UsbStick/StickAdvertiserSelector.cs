// StickAdvertiserSelector: decides, per new advertising device, whether it advertises through the USB stick (Off, Auto, Only).
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// The view of <c>LinuxBluetoothLEService</c> on the stick: it asks before the kernel advertiser is used.
/// </summary>
public interface IStickAdvertiserSelector
{
    /// <summary>
    /// The setting.
    /// </summary>
    LinuxUsbAdvertiserMode Mode { get; }

    /// <summary>
    /// True when a stick is connected or present, so that advertising is possible without the kernel advertiser.
    /// </summary>
    bool IsAdvertisingAvailable { get; }

    /// <summary>
    /// An advertiser device on a set of the stick, or null when the stick must not or cannot be used (mode Off, no stick, all sets in use).
    /// </summary>
    IBluetoothLEAdvertiserDevice? TryCreateAdvertiserDevice();

    /// <summary>
    /// Counts a device that advertises through the kernel advertiser until the returned lease is disposed.
    /// </summary>
    IDisposable TrackKernelAdvertiser();

    /// <summary>
    /// Stops what the host started on the stick (host end).
    /// </summary>
    Task ShutdownAsync();
}

/// <summary>
/// <see cref="IStickAdvertiserSelector"/> on the <see cref="LinuxStickService"/>.
/// <list type="bullet">
/// <item><c>Off</c>: always null, the stick is not touched.</item>
/// <item><c>Auto</c>: a device on the stick when one is connected and a set is free, otherwise null (the caller uses the kernel).
/// A device created while the stick was missing stays on the kernel until it is created again.</item>
/// <item><c>Only</c>: like Auto, but the caller must not fall back to the kernel (the status shows that the stick is required).</item>
/// </list>
/// </summary>
public sealed class StickAdvertiserSelector : IStickAdvertiserSelector
{
    // At most one warning per text and this interval, like the stick connection does; the first one is always written.
    private static readonly TimeSpan WarningInterval = TimeSpan.FromSeconds(5);

    private readonly LinuxStickService _service;
    private readonly ILogger<StickAdvertiserSelector> _logger;
    private readonly TimeProvider _clock;
    private readonly object _warningLock = new();
    private readonly Dictionary<string, (long Timestamp, int Suppressed)> _warnings = new();

    /// <summary>
    /// Creates the selector.
    /// </summary>
    /// <param name="service">The stick service.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="clock">Clock of the warning rate limit (the system clock when null).</param>
    public StickAdvertiserSelector(LinuxStickService service, ILogger<StickAdvertiserSelector> logger, TimeProvider? clock = null)
    {
        _service = service;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public LinuxUsbAdvertiserMode Mode => _service.Mode;

    /// <inheritdoc />
    public bool IsAdvertisingAvailable => Mode != LinuxUsbAdvertiserMode.Off
        && (_service.IsConnected || _service.Connection.ListCandidatePortNames().Count > 0);

    /// <inheritdoc />
    public IBluetoothLEAdvertiserDevice? TryCreateAdvertiserDevice()
    {
        if (Mode == LinuxUsbAdvertiserMode.Off)
        {
            return null;
        }

        var device = _service.TryCreateAdvertiserDevice();
        if (device is null)
        {
            LogNoDevice();
        }

        return device;
    }

    /// <summary>
    /// Logs why a device got no set, at Warning level so that it shows at the default log level, and tells the connect attempt of
    /// the current flow when the stick was full. "Full" (a stick is there but every set is leased) is told apart from "no stick":
    /// the consequence differs (Only: the device cannot connect, Auto: it runs on the kernel advertiser without the shaping of
    /// the stick). The connection itself already logged the rate limited "no free advertising set" line with the counts; this
    /// line names the consequence for the mode.
    /// </summary>
    private void LogNoDevice()
    {
        var only = Mode == LinuxUsbAdvertiserMode.Only;
        if (_service.IsFull)
        {
            StickConnectAttempt.NoteStickFull(Mode);
            LogLimited(only
                ? "USB stick has no free set (mode Only): the device gets no advertiser and cannot connect"
                : "USB stick has no free set (mode Auto): the device uses the kernel advertiser");
            return;
        }

        LogLimited(only
            ? "USB stick required but not available: the device gets no advertiser"
            : "USB stick not available, using the kernel advertiser");
    }

    /// <summary>
    /// Writes a Warning unless the same text was written less than <see cref="WarningInterval"/> ago: a retry loop (every
    /// attempt of a device ends here) must not flood the journal. The first line of a text is always written; the next line
    /// after a pause says how many were left out.
    /// </summary>
    /// <param name="text">The warning text; also the key of the rate limit.</param>
    private void LogLimited(string text)
    {
        var suppressed = 0;
        lock (_warningLock)
        {
            var now = _clock.GetTimestamp();
            if (_warnings.TryGetValue(text, out var last) && _clock.GetElapsedTime(last.Timestamp, now) < WarningInterval)
            {
                _warnings[text] = (last.Timestamp, last.Suppressed + 1);
                return;
            }

            suppressed = _warnings.TryGetValue(text, out last) ? last.Suppressed : 0;
            _warnings[text] = (now, 0);
        }

        _logger.LogWarning("{Text}{Suppressed}", text, suppressed > 0 ? $" ({suppressed} similar warning(s) left out)" : string.Empty);
    }

    /// <inheritdoc />
    public IDisposable TrackKernelAdvertiser() => _service.TrackKernelAdvertiser();

    /// <inheritdoc />
    public Task ShutdownAsync() => _service.ShutdownAsync();
}
