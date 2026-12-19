// Singleton that owns the one raw BLE advertisement the MCP tool advertise_raw may run at a time.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Protocol;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Control;

/// <summary>
/// What to advertise: the manufacturer data of the first phase and an optional stop telegram of the second phase.
/// </summary>
/// <param name="ManufacturerId">Company id of the manufacturer data field.</param>
/// <param name="Data">Data of the first phase (1..24 bytes).</param>
/// <param name="Interval">Advertising interval.</param>
/// <param name="TxPower">Transmit power.</param>
/// <param name="Duration">How long <paramref name="Data"/> is advertised.</param>
/// <param name="StopData">Optional data advertised after <paramref name="Duration"/> (a stop telegram), or null.</param>
/// <param name="StopDuration">How long <paramref name="StopData"/> is advertised (ignored without stop data).</param>
public sealed record AdvertiseRequest(
    ushort ManufacturerId,
    byte[] Data,
    AdvertisingInterval Interval,
    TxPowerLevel TxPower,
    TimeSpan Duration,
    byte[]? StopData,
    TimeSpan StopDuration);

/// <summary>
/// Manages the single running advertisement: state, the advertiser device lifecycle and the lease timer. The tool returns
/// right after the start; the sequence (data, optional stop data, stop) then runs by itself on the injected
/// <see cref="TimeProvider"/>. Every way to end it goes through <see cref="Terminate"/>, which never throws and never waits.
/// </summary>
public sealed class RawAdvertiser : IDisposable
{
    private readonly Lazy<IBluetoothLEService> _ble;
    private readonly TimeProvider _time;
    private readonly ControlAudit _audit;
    private readonly object _lock = new();
    private Run? _run;

    /// <summary>
    /// Creates the advertiser. The BLE service is resolved lazily, so the container start order does not matter.
    /// </summary>
    /// <param name="ble">The (traffic capturing) BLE service the advertiser device is created from.</param>
    /// <param name="time">Clock of the lease timer.</param>
    /// <param name="audit">Audit trace.</param>
    public RawAdvertiser(Lazy<IBluetoothLEService> ble, TimeProvider time, ControlAudit audit)
    {
        _ble = ble;
        _time = time;
        _audit = audit;
    }

    /// <summary>
    /// Whether an advertisement is running or being ended right now.
    /// </summary>
    public bool IsActive
    {
        get { lock (_lock) { return _run is not null; } }
    }

    /// <summary>
    /// Time until the running advertisement ends by itself (zero when none runs).
    /// </summary>
    public TimeSpan Remaining
    {
        get
        {
            lock (_lock)
            {
                return _run is null ? TimeSpan.Zero : Max(_run.Deadline - _time.GetUtcNow(), TimeSpan.Zero);
            }
        }
    }

    /// <summary>
    /// Starts the advertisement. Throws a tool error (<c>advertise_busy</c>, <c>advertise_unsupported</c>,
    /// <c>advertise_failed</c>, <c>cancelled</c> or the refusal of <paramref name="allowed"/>); after an error nothing is left running.
    /// </summary>
    /// <param name="request">What to advertise.</param>
    /// <param name="allowed">Switch check, evaluated under the lock (null result = allowed).</param>
    /// <param name="token">Cancellation of the call; a cancelled start is stopped again.</param>
    /// <returns>The end of the whole lease.</returns>
    public async Task<DateTimeOffset> StartAsync(AdvertiseRequest request, Func<OutputRefusal?> allowed, CancellationToken token)
    {
        var run = Reserve(request, allowed);
        try
        {
            var ble = _ble.Value;
            if (!await ble.IsBluetoothLEAdvertisingSupportedAsync())
            {
                throw ControlErrors.Make(ControlErrors.AdvertiseUnsupported, "This device does not support Bluetooth LE advertising.");
            }

            if (!await ble.IsBluetoothOnAsync())
            {
                throw ControlErrors.Make(ControlErrors.AdvertiseFailed, "Bluetooth is switched off.");
            }

            run.Device = ble.CreateBluetoothLEAdvertiserDevice()
                ?? throw ControlErrors.Make(ControlErrors.AdvertiseUnsupported, "The platform offers no BLE advertiser.");
            token.ThrowIfCancellationRequested();
            _audit.Info($"advertise start mfr=0x{request.ManufacturerId:X4} len={request.Data.Length} interval={request.Interval} tx={request.TxPower} "
                + $"durationMs={(int)request.Duration.TotalMilliseconds} stop={(request.StopData is null ? "no" : "yes")} hex={ShortHex(request.Data)}");
            await run.Device.StartAdvertiseAsync(request.Interval, request.TxPower, request.ManufacturerId, request.Data);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            await AbortAsync(run);
            if (ex is McpToolException)
            {
                throw;
            }

            if (ex is OperationCanceledException)
            {
                throw ControlErrors.Make(ControlErrors.Cancelled, "The request was cancelled; the advertisement was stopped.");
            }

            _audit.Error($"advertise failed: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.AdvertiseFailed, $"The platform could not start advertising: {ex.Message}");
        }

        // From here on the sequence owns the device. A terminate that arrived during the start makes it end at once.
        _ = RunSequenceAsync(run);
        lock (_lock)
        {
            if (run.Reason is not null)
            {
                throw ControlErrors.Make(ControlErrors.Cancelled, $"The advertisement was stopped while it started ({run.Reason}).");
            }
        }

        return run.Deadline;
    }

    /// <summary>
    /// Ends the running advertisement (stop data first when configured, except for <c>dispose</c>). Returns at once, the
    /// work runs in the background. Never throws.
    /// </summary>
    /// <param name="reason">Reason for the audit line (timer, stop_all, control-off, raw-off, server-stop, sleep, dispose).</param>
    /// <returns>True when a running advertisement was told to end.</returns>
    public bool Terminate(string reason)
    {
        Run? run;
        var first = false;
        lock (_lock)
        {
            run = _run;
            if (run is null)
            {
                return false;
            }

            first = run.Reason is null;
            run.Reason ??= reason;
        }

        try
        {
            if (reason == "dispose")
            {
                // The stop phase must not delay a container shutdown.
                run.Hard.Cancel();
            }

            run.Soft.Cancel();
        }
        catch (Exception ex)
        {
            _audit.Error($"advertise terminate failed ({reason}): {ex.Message}");
        }

        return first;
    }

    /// <inheritdoc />
    public void Dispose() => Terminate("dispose");

    // Takes the single slot; refuses while another advertisement lives or the switches are off.
    private Run Reserve(AdvertiseRequest request, Func<OutputRefusal?> allowed)
    {
        lock (_lock)
        {
            if (_run is not null)
            {
                var wait = Max(_run.Deadline - _time.GetUtcNow(), TimeSpan.Zero);
                _audit.Warning("advertise refused: another advertisement is running");
                throw ControlErrors.Make(
                    ControlErrors.AdvertiseBusy,
                    $"An advertisement is already running (about {(int)wait.TotalMilliseconds} ms left); wait for it or call stop_all.");
            }

            if (allowed() is { } refusal)
            {
                _audit.Warning($"advertise denied code={refusal.Code}");
                throw ControlErrors.Make(refusal.Code, refusal.Text);
            }

            var total = request.Duration + (request.StopData is null ? TimeSpan.Zero : request.StopDuration);
            return _run = new Run(request, _time.GetUtcNow() + total);
        }
    }

    // The sequence of a started advertisement: data for the duration, then (optionally) the stop data, then stop.
    private async Task RunSequenceAsync(Run run)
    {
        try
        {
            try
            {
                await Task.Delay(run.Request.Duration, _time, run.Soft.Token);
                lock (_lock)
                {
                    run.Reason ??= "timer";
                }
            }
            catch (OperationCanceledException)
            {
                // Terminate() was called: the reason is set.
            }

            await SendStopDataAsync(run);
        }
        catch (Exception ex)
        {
            _audit.Error($"advertise sequence failed: {ex.Message}");
        }
        finally
        {
            await FinishAsync(run);
        }
    }

    // The stop telegram is the safe end for hubs without a failsafe; skipped on dispose and without stop data.
    private async Task SendStopDataAsync(Run run)
    {
        if (run.Request.StopData is not { } stop || run.Reason == "dispose")
        {
            return;
        }

        try
        {
            _audit.Info($"advertise stop-data len={stop.Length} stopMs={(int)run.Request.StopDuration.TotalMilliseconds} hex={ShortHex(stop)}");
            await run.Device!.UpdateAdvertisedDataAsync(run.Request.ManufacturerId, stop);
            await Task.Delay(run.Request.StopDuration, _time, run.Hard.Token);
        }
        catch (OperationCanceledException)
        {
            // dispose: end at once
        }
        catch (Exception ex)
        {
            _audit.Error($"advertise stop-data failed: {ex.Message}");
        }
    }

    // Stops the advertiser, always disposes it and frees the slot.
    private async Task FinishAsync(Run run)
    {
        var reason = run.Reason ?? "failed";
        await StopAndDisposeAsync(run);
        lock (_lock)
        {
            if (ReferenceEquals(_run, run))
            {
                _run = null;
            }
        }

        run.Soft.Dispose();
        run.Hard.Dispose();
        _audit.Info($"advertise stop reason={reason}");
    }

    // A start that failed or was cancelled: free the slot and release the advertiser.
    private async Task AbortAsync(Run run)
    {
        run.Reason ??= "failed";
        await StopAndDisposeAsync(run);
        lock (_lock)
        {
            if (ReferenceEquals(_run, run))
            {
                _run = null;
            }
        }

        run.Soft.Dispose();
        run.Hard.Dispose();
    }

    private async Task StopAndDisposeAsync(Run run)
    {
        var device = run.Device;
        if (device is null)
        {
            return;
        }

        try
        {
            await device.StopAdvertiseAsync();
        }
        catch (Exception ex)
        {
            _audit.Error($"advertise stop call failed: {ex.Message}");
        }

        try
        {
            device.Dispose();
        }
        catch (Exception ex)
        {
            _audit.Error($"advertise dispose failed: {ex.Message}");
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static string ShortHex(byte[] data) => Convert.ToHexString(data, 0, Math.Min(data.Length, 32));

    // State of one advertisement; Reason is set once by the first end request (under the lock).
    private sealed class Run(AdvertiseRequest request, DateTimeOffset deadline)
    {
        public AdvertiseRequest Request { get; } = request;
        public DateTimeOffset Deadline { get; } = deadline;
        public IBluetoothLEAdvertiserDevice? Device { get; set; }
        public string? Reason { get; set; }

        // Soft: ends the data phase (any terminate). Hard: also ends the stop-data phase (dispose only).
        public CancellationTokenSource Soft { get; } = new();
        public CancellationTokenSource Hard { get; } = new();
    }
}
