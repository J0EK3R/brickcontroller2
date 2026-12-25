// ScanService: UI facade over IDeviceManager.ScanAsync (one scan at a time, auto stop).
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using Microsoft.Extensions.Logging;

namespace BrickController2.Web.Services;

/// <summary>
/// Starts and stops the Bluetooth scan. The core adds every recognised device to the saved list while scanning,
/// so the UI only has to show the list and the scan state.
/// </summary>
public sealed class ScanService
{
    private readonly IDeviceManager _deviceManager;
    private readonly ILogger<ScanService> _logger;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _task;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public ScanService(IDeviceManager deviceManager, ILogger<ScanService> logger)
    {
        _deviceManager = deviceManager;
        _logger = logger;
        AutoStop = TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// Scan duration after which the scan stops by itself.
    /// </summary>
    public TimeSpan AutoStop { get; set; }

    /// <summary>
    /// True while a scan is running.
    /// </summary>
    public bool IsScanning
    {
        get
        {
            lock (_lock)
            {
                return _task is { IsCompleted: false };
            }
        }
    }

    /// <summary>
    /// Message of the last finished scan (empty when none or when it was fine). It is the English source text; pages show it
    /// with <c>L[LastMessage, LastMessageArgs]</c>, so every browser reads it in its own language.
    /// </summary>
    public string LastMessage { get; private set; } = string.Empty;

    /// <summary>
    /// Arguments of the <see cref="LastMessage"/> format string.
    /// </summary>
    public object[] LastMessageArgs { get; private set; } = [];

    /// <summary>
    /// Number of devices that were added by the last scan.
    /// </summary>
    public int LastFoundCount { get; private set; }

    /// <summary>
    /// Starts a scan unless one is already running.
    /// </summary>
    /// <returns>True when a scan was started.</returns>
    public async Task<bool> StartAsync()
    {
        if (!await _deviceManager.IsBluetoothOnAsync())
        {
            SetMessage(UiText.Key("Bluetooth is off or no adapter was found."));
            return false;
        }

        lock (_lock)
        {
            if (_task is { IsCompleted: false })
            {
                return false;
            }

            SetMessage(string.Empty);
            var before = _deviceManager.Devices.Count;
            _cts = new CancellationTokenSource(AutoStop);
            var token = _cts.Token;
            _task = Task.Run(() => RunAsync(before, token));
            return true;
        }
    }

    /// <summary>
    /// Stops a running scan (returns immediately; the scan task ends shortly after).
    /// </summary>
    public void Stop()
    {
        lock (_lock)
        {
            _cts?.Cancel();
        }
    }

    /// <summary>
    /// Runs one scan to completion and records its outcome.
    /// </summary>
    private async Task RunAsync(int countBefore, CancellationToken token)
    {
        try
        {
            var ok = await _deviceManager.ScanAsync(token).ConfigureAwait(false);
            LastFoundCount = Math.Max(0, _deviceManager.Devices.Count - countBefore);
            SetMessage(ok ? string.Empty : UiText.Key("The scan failed (see the status page log)."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan failed");
            SetMessage(UiText.Key("The scan failed: {0}"), ex.Message);
        }
    }

    /// <summary>
    /// Stores the message of the scan together with its format arguments.
    /// </summary>
    private void SetMessage(string message, params object[] args)
    {
        LastMessageArgs = args;
        LastMessage = message;
    }
}
