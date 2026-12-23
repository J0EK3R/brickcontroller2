using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Bluetooth.LE;
using Android.Runtime;
using BrickController2.Droid.Extensions;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

#pragma warning disable CS8602 // Dereference of a possibly null reference (Android builder results)
#pragma warning disable CS8603 // Possible null reference return (Android builder results)
#pragma warning disable CA1416 // Validate platform compatibility

namespace BrickController2.Droid.PlatformServices.BluetoothLE;

/// <summary>
/// Owns ONE Android advertising set and its callback and is the platform part of the advertising shaper.
/// All asynchronous results of the Android API arrive through this callback; this class turns them into
/// awaitable operations with a timeout and makes sure that failures are visible, that no set is leaked
/// when a callback arrives late and that the loop never continues on the binder thread.
/// </summary>
internal class AdvertisingSetSlot : AdvertisingSetCallback, IAdvertisingSlot
{
    /// <summary>
    /// A pending operation is awaited till this timespan expires
    /// </summary>
    private static readonly TimeSpan WaitAsyncTimeout = TimeSpan.FromMilliseconds(100);

    private readonly BluetoothLeAdvertiser _advertiser;
    private readonly TimeSpan _startTimeout;
    private readonly ILogger _logger;
    private readonly int _index;

    // The pending completion sources are exchanged atomically by the callbacks (binder thread) and the
    // operations (caller thread), so a result is consumed exactly once.
    // Android gives no request id: a late callback of an operation that already timed out can complete the
    // NEXT operation of the same kind early. Binder calls stay ordered, so data is never lost or reordered;
    // only the wait returns early. This is accepted on purpose.
    private TaskCompletionSource<bool>? _advertisingStarted;
    private TaskCompletionSource<bool>? _advertisingStopped;
    private TaskCompletionSource<bool>? _advertisingUpdated;
    private TaskCompletionSource<bool>? _advertisingEnabled;

    /// <summary>
    /// The running advertising set, null if none is running (written by the callbacks)
    /// </summary>
    private volatile AdvertisingSet? _advertisingSet;

    /// <summary>
    /// true between the call of StartAdvertisingSet and its callback. Android refuses a second start with
    /// the same callback while the first one is not answered yet.
    /// </summary>
    private volatile bool _startPending;

    /// <summary>
    /// true after Stop / Dispose: a start callback arriving late must stop its set at once
    /// </summary>
    private volatile bool _stopRequested = true;

    private volatile bool _disposed;

    // parameters of the last start, kept to restart a failed set 
    private AdvertisingSetParameters? _parameters;
    private ushort _manufacturerId;
    private byte[] _latestData = Array.Empty<byte>();

    // data (and manufacturer id) that the pending start call was issued with: if a newer value arrived before the
    // start callback, the started set is carrying old data and is corrected in OnAdvertisingSetStarted
    private byte[] _startedData = Array.Empty<byte>();
    private ushort _startedManufacturerId;

    /// <summary>
    /// Creates a slot for one advertising set.
    /// </summary>
    /// <param name="advertiser">the Android advertiser</param>
    /// <param name="logger">logger used for failure states</param>
    /// <param name="index">number of the set (used in log messages)</param>
    /// <param name="startTimeout">time the start callback may take; longer than the other callbacks because a slow start
    /// is not a failure (a success returns at once)</param>
    public AdvertisingSetSlot(BluetoothLeAdvertiser advertiser, ILogger logger, int index = 0, TimeSpan? startTimeout = null)
    {
        _startTimeout = startTimeout ?? WaitAsyncTimeout;
        _advertiser = advertiser;
        _logger = logger;
        _index = index;
    }

    /// <inheritdoc />
    public event Action<IAdvertisingSlot>? Lost;

    /// <inheritdoc />
    public string? LastFailure => _lastFailure;

    /// <inheritdoc />
    public int CallbackTimeouts => _callbackTimeouts;

    private volatile string? _lastFailure;
    private int _callbackTimeouts;

    /// <summary>
    /// true if an advertising set is running
    /// </summary>
    public bool IsActive => _advertisingSet != null;

    /// <inheritdoc />
    public Task<bool> StartAsync(AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        _parameters = new AdvertisingSetParameters.Builder()
            .SetLegacyMode(true)
            .SetConnectable(true)
            .SetScannable(true)
            .SetInterval(advertisingInterval.ToInterval())
            .SetTxPowerLevel(txPowerLevel.ToTxPowerLevel())
            .Build();
        _manufacturerId = manufacturerId;
        _latestData = rawData;
        _stopRequested = false;

        return StartCoreAsync();
    }

    /// <summary>
    /// Replaces the advertised data of the running set in place.
    /// A slot never restarts itself: if no set is running the call fails and the owner (the shaper) decides how to
    /// continue, so there is exactly one place that owns restart logic.
    /// The data is remembered as the newest one even if the update fails, a start callback that arrives late then
    /// carries the newest data (see <see cref="SendNewestDataIfChanged"/>) or is stopped.
    /// </summary>
    /// <returns>false if the set could not be updated; a timeout of the callback is not a failure</returns>
    public Task<bool> UpdateAsync(ushort manufacturerId, byte[] rawData) => ReplaceDataAsync(manufacturerId, rawData, false);

    /// <summary>
    /// Replaces the advertised data with the advertising switched off meanwhile, so a new advertising event
    /// starts as soon as it is switched on again. If a step fails the set may stay switched off; the owner then
    /// stops it, so it never keeps old data on air.
    /// </summary>
    public Task<bool> KickAsync(ushort manufacturerId, byte[] rawData) => ReplaceDataAsync(manufacturerId, rawData, true);

    /// <summary>
    /// Replaces the data of the running set, optionally between switching the advertising off and on.
    /// </summary>
    private async Task<bool> ReplaceDataAsync(ushort manufacturerId, byte[] rawData, bool kick)
    {
        _manufacturerId = manufacturerId;
        _latestData = rawData;

        AdvertisingSet? advertisingSet = _advertisingSet;
        if (_stopRequested || _disposed || advertisingSet == null)
        {
            return false;
        }

        return (!kick || await SetEnabledAsync(advertisingSet, false).ConfigureAwait(false))
            && await SetDataAsync(advertisingSet, manufacturerId, rawData).ConfigureAwait(false)
            && (!kick || await SetEnabledAsync(advertisingSet, true).ConfigureAwait(false));
    }

    /// <summary>
    /// Hands new data to the set and waits for the callback.
    /// </summary>
    private async Task<bool> SetDataAsync(AdvertisingSet advertisingSet, ushort manufacturerId, byte[] rawData)
    {
        TaskCompletionSource<bool> advertisingUpdated = NewCompletionSource();
        _advertisingUpdated = advertisingUpdated;

        try
        {
            advertisingSet.SetAdvertisingData(BuildData(manufacturerId, rawData));

            return await WaitForResultAsync(advertisingUpdated, "updating the advertised data").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _advertisingUpdated, null, advertisingUpdated);
            _logger.LogWarning(ex, "Advertising set {Index}: updating the advertised data failed", _index);
            return false;
        }
    }

    /// <summary>
    /// Switches the advertising of the set on or off and waits for the callback.
    /// </summary>
    private async Task<bool> SetEnabledAsync(AdvertisingSet advertisingSet, bool enable)
    {
        TaskCompletionSource<bool> advertisingEnabled = NewCompletionSource();
        _advertisingEnabled = advertisingEnabled;

        try
        {
            // no duration limit, no limit of extended advertising events
            advertisingSet.EnableAdvertising(enable, 0, 0);

            return await WaitForResultAsync(advertisingEnabled, enable ? "enabling the advertising" : "disabling the advertising").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _advertisingEnabled, null, advertisingEnabled);
            _logger.LogWarning(ex, "Advertising set {Index}: switching the advertising {State} failed", _index, enable ? "on" : "off");
            return false;
        }
    }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        // a start callback that arrives after this point stops its set at once
        _stopRequested = true;

        if (_advertisingSet == null && !_startPending)
        {
            return;
        }

        TaskCompletionSource<bool> advertisingStopped = NewCompletionSource();
        _advertisingStopped = advertisingStopped;

        try
        {
            _advertiser.StopAdvertisingSet(this);

            await WaitForResultAsync(advertisingStopped, "stopping the advertising set").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _advertisingStopped, null, advertisingStopped);
            _logger.LogWarning(ex, "Advertising set {Index}: stopping failed", _index);
        }
    }

    /// <summary>
    /// Stops the set if it is still running and ignores all callbacks afterwards.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _stopRequested = true;

            try
            {
                if (_advertisingSet != null || _startPending)
                {
                    _advertiser.StopAdvertisingSet(this);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Advertising set {Index}: stopping on dispose failed", _index);
            }

            _disposed = true;
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Starts the set with the stored parameters and the newest data.
    /// </summary>
    private async Task<bool> StartCoreAsync()
    {
        TaskCompletionSource<bool> advertisingStarted = NewCompletionSource();
        _advertisingStarted = advertisingStarted;
        _startedManufacturerId = _manufacturerId;
        _startedData = _latestData;
        _startPending = true;

        try
        {
            // https://developer.android.com/reference/android/bluetooth/le/BluetoothLeAdvertiser#startAdvertisingSet(android.bluetooth.le.AdvertisingSetParameters,%20android.bluetooth.le.AdvertiseData,%20android.bluetooth.le.AdvertiseData,%20android.bluetooth.le.PeriodicAdvertisingParameters,%20android.bluetooth.le.AdvertiseData,%20android.bluetooth.le.AdvertisingSetCallback)
            // possible exception: IllegalArgumentException
            _advertiser.StartAdvertisingSet(_parameters, BuildData(_manufacturerId, _latestData), null, null, null, this);

            await WaitForResultAsync(advertisingStarted, "starting the advertising set", _startTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _startPending = false;
            Interlocked.CompareExchange(ref _advertisingStarted, null, advertisingStarted);
            _logger.LogWarning(ex, "Advertising set {Index}: start failed", _index);
        }

        return IsActive;
    }

    /// <summary>
    /// Awaits a pending operation until its callback arrived or the timeout expired.
    /// </summary>
    /// <returns>false if the callback reported a failure, true on success or on timeout</returns>
    private async Task<bool> WaitForResultAsync(TaskCompletionSource<bool> completionSource, string operation, TimeSpan? timeout = null)
    {
        TimeSpan wait = timeout ?? WaitAsyncTimeout;
        try
        {
            return await completionSource.Task.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Interlocked.Increment(ref _callbackTimeouts);
            // the callback may still arrive later, the state is then corrected by the callback
            _logger.LogDebug("Advertising set {Index}: no callback within {Timeout} ms while {Operation}", _index, wait.TotalMilliseconds, operation);
            return true;
        }
    }

    /// <summary>
    /// A start callback can arrive after the start timeout, or after a newer value was handed over while the start
    /// was in flight. The set then carries the data of the start call; the update rounds skipped it because it was
    /// not running yet. Without this correction the old telegram would stay on air until the next change.
    /// </summary>
    private void SendNewestDataIfChanged(AdvertisingSet advertisingSet)
    {
        byte[] latestData = _latestData;
        ushort latestManufacturerId = _manufacturerId;

        if (ReferenceEquals(latestData, _startedData) && latestManufacturerId == _startedManufacturerId)
        {
            return;
        }

        try
        {
            // the result arrives in OnAdvertisingDataSet; a failure is logged there
            advertisingSet.SetAdvertisingData(BuildData(latestManufacturerId, latestData));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Advertising set {Index}: sending the newest data after the start failed", _index);
        }
    }

    /// <summary>
    /// Creates a completion source whose continuation never runs on the thread that completes it
    /// (the Android binder callback thread).
    /// </summary>
    private static TaskCompletionSource<bool> NewCompletionSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Builds the advertised data: only the manufacturer specific data.
    /// </summary>
    private static AdvertiseData BuildData(ushort manufacturerId, byte[] rawData)
        => new AdvertiseData.Builder().AddManufacturerData(manufacturerId, rawData).Build();

    /// <summary>
    /// Completes a pending operation exactly once and logs a failure status.
    /// </summary>
    private void Complete(ref TaskCompletionSource<bool>? field, AdvertiseResult status, string operation)
    {
        bool success = status == AdvertiseResult.Success;
        if (!success)
        {
            _lastFailure = $"{operation}: {status}";
            _logger.LogWarning("Advertising set {Index}: {Operation} failed with status {Status}", _index, operation, status);
        }

        Interlocked.Exchange(ref field, null)?.TrySetResult(success);
    }

    public override void OnAdvertisingDataSet(AdvertisingSet? advertisingSet, [GeneratedEnum] AdvertiseResult status)
    {
        base.OnAdvertisingDataSet(advertisingSet, status);

        if (!_disposed)
        {
            Complete(ref _advertisingUpdated, status, "updating the advertised data");
        }
    }

    public override void OnAdvertisingEnabled(AdvertisingSet? advertisingSet, bool enable, [GeneratedEnum] AdvertiseResult status)
    {
        base.OnAdvertisingEnabled(advertisingSet, enable, status);

        if (!_disposed)
        {
            Complete(ref _advertisingEnabled, status, "switching the advertising on or off");
        }
    }

    public override void OnAdvertisingSetStarted(AdvertisingSet? advertisingSet, int txPower, [GeneratedEnum] AdvertiseResult status)
    {
        base.OnAdvertisingSetStarted(advertisingSet, txPower, status);

        if (_disposed)
        {
            return;
        }

        _startPending = false;

        if (status == AdvertiseResult.Success && advertisingSet != null)
        {
            if (_stopRequested)
            {
                // late start after Stop: do not leave a set running that nobody stops any more
                _advertiser.StopAdvertisingSet(this);
            }
            else
            {
                _advertisingSet = advertisingSet;
                SendNewestDataIfChanged(advertisingSet);
            }
        }

        Complete(ref _advertisingStarted, status, "starting the advertising set");
    }

    public override void OnAdvertisingSetStopped(AdvertisingSet? advertisingSet)
    {
        base.OnAdvertisingSetStopped(advertisingSet);

        bool wasRunning = _advertisingSet != null;
        _advertisingSet = null;

        if (!_disposed)
        {
            Interlocked.Exchange(ref _advertisingStopped, null)?.TrySetResult(true);

            // a set that disappears although nobody asked for it is reported to the owner
            if (wasRunning && !_stopRequested)
            {
                Lost?.Invoke(this);
            }
        }
    }
}
