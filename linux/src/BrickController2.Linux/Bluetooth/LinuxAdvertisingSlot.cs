// LinuxAdvertisingSlot: IAdvertisingSlot (the seam of the advertising shaper) on top of one IAdvertisingTransport instance.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// One advertising set of the host: one kernel / BlueZ advertising instance. The data of a running set is replaced in place
/// by a second <see cref="IAdvertisingTransport.SetAsync"/> on the same instance number (no remove / add in between, so the
/// controller never has a moment without data). The slot never restarts itself: when the kernel dropped the instance
/// (adapter reset, power off, rfkill) it reports <see cref="Lost"/> once and the shaper decides what happens next.
/// </summary>
public sealed class LinuxAdvertisingSlot : IAdvertisingSlot
{
    /// <summary>
    /// Management statuses that mean "the instance (or the whole controller state) is gone": invalid parameters (the
    /// instance does not exist any more), not powered, invalid index (adapter vanished) and rfkilled.
    /// </summary>
    private static readonly byte[] LostStatuses = [0x0D, 0x0F, 0x11, 0x12];

    private readonly IAdvertisingTransport _transport;
    private readonly AdvertisingInstancePool _pool;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    // serialises the transport calls of this slot: a stop waits for a data command that is still running, so the
    // instance cannot be re-created after it was removed (and its number cannot be taken over by a new owner meanwhile)
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int? _instance;
    private bool _active;
    private bool _lostRaised;
    private bool _failing; // the last data command failed: later failures of the same run are only logged at debug level
    private bool _disposed;
    private AdvertisingInterval _interval;
    private TxPowerLevel _txPower;

    /// <summary>
    /// Creates a slot that is not started yet.
    /// </summary>
    /// <param name="transport">Transport that owns the instances.</param>
    /// <param name="pool">Instance numbers, shared with the other advertisers of the host.</param>
    /// <param name="logger">Logger.</param>
    public LinuxAdvertisingSlot(IAdvertisingTransport transport, AdvertisingInstancePool pool, ILogger logger)
    {
        _transport = transport;
        _pool = pool;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsActive
    {
        get
        {
            lock (_lock)
            {
                return _active;
            }
        }
    }

    /// <inheritdoc />
    public event Action<IAdvertisingSlot>? Lost;

    /// <summary>
    /// The instance number in use, or null when the slot is stopped (tests, diagnostics).
    /// </summary>
    public int? Instance
    {
        get
        {
            lock (_lock)
            {
                return _instance;
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> StartAsync(AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        int instance;
        lock (_lock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_instance is null)
            {
                // the number comes from the top of the transport's range, like for LinuxAdvertiserDevice
                _instance = _pool.Acquire(_transport.MaxInstances);
                if (_instance is null)
                {
                    _logger.LogWarning("No free advertising instance for a new set");
                    return false;
                }
            }

            instance = _instance.Value;
            _interval = advertisingInterval;
            _txPower = txPowerLevel;
            _lostRaised = false;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                await _transport.SetAsync(instance, manufacturerId, rawData, advertisingInterval, txPowerLevel).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFailure(ex, "Starting", instance);
                ReleaseNumber(instance);
                return false;
            }

            LogRecovered(instance);
            bool stoppedMeanwhile;
            lock (_lock)
            {
                stoppedMeanwhile = _disposed || _instance != instance;
                _active = !stoppedMeanwhile;
            }

            if (stoppedMeanwhile)
            {
                // stopped while the command ran: take the instance down again so it does not leak
                await RemoveQuietlyAsync(instance).ConfigureAwait(false);
                return false;
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdateAsync(ushort manufacturerId, byte[] rawData)
    {
        int instance;
        AdvertisingInterval interval;
        TxPowerLevel txPower;
        lock (_lock)
        {
            if (!_active || _instance is null)
            {
                return false;
            }

            (instance, interval, txPower) = (_instance.Value, _interval, _txPower);
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                // a stop that came in while this call waited for the gate: the instance is gone, do not re-create it
                if (!_active || _instance != instance)
                {
                    return false;
                }
            }

            try
            {
                // the same instance number: the transport replaces the data in place
                await _transport.SetAsync(instance, manufacturerId, rawData, interval, txPower).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFailure(ex, "Updating", instance);
                if (ex is MgmtCommandException mgmt && Array.IndexOf(LostStatuses, mgmt.Status) >= 0)
                {
                    await MarkLostAsync(instance).ConfigureAwait(false);
                }

                return false;
            }

            LogRecovered(instance);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Logs a failed data command: a warning (message only, no stack trace) for the first failure of a run, debug output for the
    /// following ones, so a controller that refuses commands for a while does not fill the log once per second.
    /// </summary>
    private void LogFailure(Exception ex, string what, int instance)
    {
        bool first;
        lock (_lock)
        {
            first = !_failing;
            _failing = true;
        }

        if (first)
        {
            _logger.LogWarning("{What} advertising instance {Instance} failed: {Reason} (further failures are logged at debug level until a command works)", what, instance, ex.Message);
        }
        else
        {
            _logger.LogDebug("{What} advertising instance {Instance} failed again: {Reason}", what, instance, ex.Message);
        }
    }

    /// <summary>
    /// Logs once that commands work again after a failed run.
    /// </summary>
    private void LogRecovered(int instance)
    {
        bool was;
        lock (_lock)
        {
            was = _failing;
            _failing = false;
        }

        if (was)
        {
            _logger.LogInformation("Advertising instance {Instance} works again", instance);
        }
    }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        int? instance;
        lock (_lock)
        {
            instance = _instance;
            _instance = null;
            _active = false;
        }

        if (instance is not { } number)
        {
            return; // already stopped: idempotent
        }

        // wait for a data command that is still running (see _gate), then remove
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _transport.RemoveAsync(number).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stopping advertising instance {Instance} failed", number);
        }
        finally
        {
            _pool.Release(number);
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
        }

        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // dispose must not throw
            _logger.LogWarning(ex, "Disposing an advertising slot failed");
        }
    }

    /// <summary>
    /// The kernel dropped the instance: deactivate, untrack it in the transport (otherwise the keep-alive would bring the
    /// stale telegram back and refresh it for ever, owned by nobody), give the number back and raise <see cref="Lost"/> once.
    /// </summary>
    private async Task MarkLostAsync(int instance)
    {
        bool dropped, raise = false;
        lock (_lock)
        {
            dropped = _instance == instance;
            if (dropped)
            {
                _instance = null;
                _active = false;
                raise = !_lostRaised;
                _lostRaised = true;
            }
        }

        if (dropped)
        {
            // the transport untracks first, so the removal may fail (adapter off) without leaving the instance tracked
            await RemoveQuietlyAsync(instance).ConfigureAwait(false);
            _pool.Release(instance);
        }

        if (raise)
        {
            // runs on the caller's thread: the owner (the shaper) must not block in its handler
            Lost?.Invoke(this);
        }
    }

    /// <summary>
    /// A failed start: forget the instance number so a later start takes a fresh one.
    /// </summary>
    private void ReleaseNumber(int instance)
    {
        lock (_lock)
        {
            if (_instance == instance)
            {
                _instance = null;
                _active = false;
            }
        }

        _pool.Release(instance);
    }

    /// <summary>
    /// Removes an instance that was started after the slot had been stopped; failures are only logged.
    /// </summary>
    private async Task RemoveQuietlyAsync(int instance)
    {
        try
        {
            await _transport.RemoveAsync(instance).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Removing the late advertising instance {Instance} failed", instance);
        }
    }
}
