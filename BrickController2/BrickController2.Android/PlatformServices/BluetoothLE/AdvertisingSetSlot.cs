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
    private readonly int _intervalOverrideMs;
    private readonly AdvertisingSetType _type;

    // The pending completion sources are exchanged atomically by the callbacks (binder thread) and the
    // operations (caller thread), so a result is consumed exactly once.
    // Android gives no request id: a late callback of an operation that already timed out can complete the
    // NEXT operation of the same kind early. Binder calls stay ordered, so data is never lost or reordered;
    // only the wait returns early. This is accepted on purpose.
    private TaskCompletionSource<bool>? _advertisingStarted;
    private TaskCompletionSource<bool>? _advertisingStopped;
    private TaskCompletionSource<bool>? _advertisingUpdated;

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
    /// <param name="intervalOverrideMs">advertising interval in milliseconds that replaces the one the device requests, 0 = use the device's</param>
    /// <param name="type">advertising type (connectable / scannable flags of the legacy parameters)</param>
    public AdvertisingSetSlot(BluetoothLeAdvertiser advertiser, ILogger logger, int index = 0, TimeSpan? startTimeout = null, int intervalOverrideMs = 0, AdvertisingSetType type = AdvertisingSetType.Connectable)
    {
        _intervalOverrideMs = intervalOverrideMs;
        _type = type;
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

    // callback bookkeeping (diagnostics): one immutable stamp per callback kind, so time and status are read together;
    // the counters are updated with Interlocked. Cost per call: one small allocation and a clock read.
    private volatile AdvertisingCallbackStamp? _lastStartCallback;
    private volatile AdvertisingCallbackStamp? _lastUpdateCallback;
    private volatile AdvertisingCallbackStamp? _lastStopCallback;
    private long _lastUpdateIssuedTicks;
    private long _updatesIssued;
    private long _callbacksReceived;

    // what the set was really started with (diagnostics, written by StartAsync)
    private volatile string? _startedType;
    private double _startedIntervalMs;

    /// <inheritdoc />
    public AdvertisingSlotCallbackInfo? CallbackInfo
    {
        get
        {
            long issued = Interlocked.Read(ref _lastUpdateIssuedTicks);
            return new AdvertisingSlotCallbackInfo(
                _lastStartCallback,
                _lastUpdateCallback,
                _lastStopCallback,
                issued == 0 ? null : new DateTimeOffset(issued, TimeSpan.Zero),
                Interlocked.Read(ref _updatesIssued),
                Interlocked.Read(ref _callbacksReceived),
                Volatile.Read(ref _callbackTimeouts),
                _startedType,
                _startedType == null ? null : Volatile.Read(ref _startedIntervalMs));
        }
    }

    /// <summary>
    /// true if an advertising set is running
    /// </summary>
    public bool IsActive => _advertisingSet != null;

    /// <inheritdoc />
    public Task<bool> StartAsync(AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        // a start queued on the pool thread can run after the slot was disposed: it must not start a set
        if (_disposed)
        {
            return Task.FromResult(false);
        }

        int interval = ResolveInterval(advertisingInterval);
        _parameters = new AdvertisingSetParameters.Builder()
            .SetLegacyMode(true)
            .SetConnectable(_type == AdvertisingSetType.Connectable)
            .SetScannable(_type != AdvertisingSetType.NonConnectable)
            .SetInterval(interval)
            .SetTxPowerLevel(txPowerLevel.ToTxPowerLevel())
            .Build();
        Volatile.Write(ref _startedIntervalMs, interval * IntervalUnitMs);
        _startedType = _type.ToString();
        _manufacturerId = manufacturerId;
        _latestData = rawData;
        _stopRequested = false;

        return StartCoreAsync();
    }

    /// <summary>
    /// Length of one unit of the Android advertising interval in milliseconds.
    /// </summary>
    private const double IntervalUnitMs = 0.625;

    /// <summary>
    /// The interval this set starts with in Android units: the override if one is set (clamped to the limits of the platform,
    /// IntervalMin is 160 units = 100 ms, so a shorter override is raised to that), else the one the device requested.
    /// </summary>
    private int ResolveInterval(AdvertisingInterval requested)
    {
        if (_intervalOverrideMs <= 0)
        {
            return requested.ToInterval();
        }

        int units = (int)Math.Round(_intervalOverrideMs / IntervalUnitMs);
        return Math.Clamp(units, AdvertisingSetParameters.IntervalMin, AdvertisingSetParameters.IntervalMax);
    }

    /// <summary>
    /// Replaces the advertised data of the running set in place.
    /// A slot never restarts itself: if no set is running the call fails and the owner (the shaper) decides how to
    /// continue, so there is exactly one place that owns restart logic.
    /// The data is remembered as the newest one even if the update fails, a start callback that arrives late then
    /// carries the newest data (see <see cref="SendNewestDataIfChanged"/>) or is stopped.
    /// </summary>
    /// <returns>false if the set could not be updated; a timeout of the callback is not a failure</returns>
    public async Task<bool> UpdateAsync(ushort manufacturerId, byte[] rawData)
    {
        _manufacturerId = manufacturerId;
        _latestData = rawData;

        if (_stopRequested || _disposed)
        {
            return false;
        }

        AdvertisingSet? advertisingSet = _advertisingSet;
        if (advertisingSet == null)
        {
            return false;
        }

        TaskCompletionSource<bool> advertisingUpdated = NewCompletionSource();
        _advertisingUpdated = advertisingUpdated;

        try
        {
            NoteUpdateIssued();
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
    /// <remarks>
    /// This hides <c>Java.Lang.Object.Dispose()</c> on purpose and never calls it. That base method is what releases
    /// the Java peer (it removes the peer, deletes the global reference and suppresses finalization), while
    /// <c>Dispose(bool)</c> of the base class is empty. Android keeps the callback registered until the stop callback
    /// was delivered, and that is posted to the main looper, so it arrives AFTER Dispose returned. A released peer
    /// makes the late callback fail with "Unable to activate instance ... from native handle" or an
    /// ObjectDisposedException in the base call.
    /// Instead the peer is left to the garbage collector: as long as Java still references the callback the managed
    /// object is kept alive, afterwards it is collected normally. Late callbacks (stop, a start answered after
    /// Dispose, a data update) therefore always find a valid peer and are ignored through <see cref="_disposed"/>.
    /// The class implements <see cref="IAdvertisingSlot"/> (an <see cref="IDisposable"/>), so this method also
    /// re-implements <see cref="IDisposable.Dispose"/> and is what calls through the interface reach.
    /// Nothing is overridden for the finalizer: it has nothing to clean up and must not touch the advertiser.
    /// </remarks>
    public new void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // Publish the flag BEFORE reading _startPending: a start issued concurrently either sees _disposed
        // (and stops its own set, see StopIfDisposedDuringStart) or is seen here as pending.
        _stopRequested = true;
        _disposed = true;
        Interlocked.MemoryBarrier();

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

            StopIfDisposedDuringStart();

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
    /// Closes the race between a start and a concurrent dispose: Dispose may have looked at the (not yet set) pending
    /// flag before the start call was issued. The start then checks the flag again after the call and stops the
    /// set it just requested, otherwise it would transmit without an owner. A second stop is harmless.
    /// </summary>
    private void StopIfDisposedDuringStart()
    {
        // pairs with the barrier in Dispose: either this sees _disposed or Dispose sees _startPending
        Interlocked.MemoryBarrier();
        if (_disposed)
        {
            _advertiser.StopAdvertisingSet(this);
        }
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
            NoteUpdateIssued();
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
    /// Counts an update that is about to be issued to the platform and remembers the time (diagnostics).
    /// </summary>
    private void NoteUpdateIssued()
    {
        Interlocked.Increment(ref _updatesIssued);
        Interlocked.Exchange(ref _lastUpdateIssuedTicks, DateTimeOffset.UtcNow.UtcTicks);
    }

    /// <summary>
    /// Creates the stamp of a callback that just arrived and counts it (diagnostics).
    /// </summary>
    private AdvertisingCallbackStamp NoteCallback(AdvertiseResult status, string? text = null)
    {
        Interlocked.Increment(ref _callbacksReceived);
        return new AdvertisingCallbackStamp(DateTimeOffset.UtcNow, text ?? status.ToString());
    }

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
            _lastUpdateCallback = NoteCallback(status);
            Complete(ref _advertisingUpdated, status, "updating the advertised data");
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
        _lastStartCallback = NoteCallback(status);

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
            _lastStopCallback = NoteCallback(AdvertiseResult.Success, "Stopped");
            Interlocked.Exchange(ref _advertisingStopped, null)?.TrySetResult(true);

            // a set that disappears although nobody asked for it is reported to the owner
            if (wasRunning && !_stopRequested)
            {
                Lost?.Invoke(this);
            }
        }
    }
}
