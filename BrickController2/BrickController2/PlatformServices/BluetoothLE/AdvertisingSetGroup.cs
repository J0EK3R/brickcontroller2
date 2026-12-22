using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// Advertises the same data with several advertising sets in parallel.
    /// Every set sends an advertising event only every advertising interval, so with N sets a changed value
    /// reaches the air sooner on average. All sets always carry byte identical data.
    /// <para>
    /// The first set starts at once; the others follow one after the other, delayed by the stagger delay, in the
    /// background. If an extra set cannot be started the group keeps the sets that work, one set behaves
    /// exactly like a single advertiser.
    /// </para>
    /// <para>
    /// Invariant: after a value change no set stays on air with older data beyond a bounded retry. A set that
    /// cannot be given the newest data is stopped (an extra set until the next start, the first set until the next
    /// update). A set that becomes active late is brought up to date at once (<see cref="IAdvertisingSlot.Activated"/>).
    /// </para>
    /// </summary>
    public class AdvertisingSetGroup : IBluetoothLEAdvertiserDevice
    {
        private readonly IReadOnlyList<IAdvertisingSlot> _slots;
        private readonly TimeSpan _staggerDelay;
        private readonly TimeSpan _minUpdateInterval;
        private readonly ILogger _logger;

        /// <summary>
        /// Number of additional attempts to give the first set the newest data before it is stopped
        /// </summary>
        private const int FirstSetRetries = 2;

        /// <summary>
        /// Serializes update rounds and the start of extra sets, so a set that is just starting cannot miss a change.
        /// </summary>
        private readonly SemaphoreSlim _gate = new(1, 1);

        /// <summary>
        /// protects the newest data and the flags below
        /// </summary>
        private readonly object _dataLock = new();

        /// <summary>
        /// extra sets whose update failed; they are not touched again until the next start
        /// </summary>
        private readonly HashSet<IAdvertisingSlot> _droppedSlots = new();

        /// <summary>
        /// Version of the data that each set was last handed (start or update), 0 = none.
        /// A set whose version is behind <see cref="_version"/> may carry old data.
        /// </summary>
        private readonly long[] _slotVersions;

        private AdvertisingInterval _advertisingInterval;
        private TxPowerLevel _txPowerLevel;
        private bool _firstSetStopped;  // the first set was stopped after failed updates and is restarted by the next round
        private ushort _manufacturerId;
        private byte[] _latestData = Array.Empty<byte>();
        private long _version;      // counts the received updates
        private long _sentVersion;  // version of the data that the last update round has sent
        private bool _stopped = true;
        private bool _disposed;

        /// <summary>
        /// Counts the starts; Stop and Dispose count it too. A start or a ramp-up that carries an older number
        /// has been superseded (by a stop, a dispose or a newer start) and must not start any set.
        /// </summary>
        private long _startGeneration;

        // Ramp-up of the current start. Both are published under _dataLock BEFORE the first set is started,
        // so a concurrent stop always finds the token source; the task is published only if the start is still
        // current, so a stop either prevents the ramp-up or finds its task. A token source is disposed only by
        // Stop (after the task ended); a superseded one is just cancelled (it holds no unmanaged resources).
        private CancellationTokenSource? _rampUpTokenSource;
        private Task _rampUpTask = Task.CompletedTask;

        /// <summary>
        /// Creates the group.
        /// </summary>
        /// <param name="slots">the sets; the first one is started first and is the only one that is restarted after a failure</param>
        /// <param name="staggerDelay">delay between the starts of two sets</param>
        /// <param name="minUpdateInterval">minimum spacing between two updates, see <see cref="MinUpdateInterval"/></param>
        /// <param name="logger">logger for the number of running sets</param>
        public AdvertisingSetGroup(IReadOnlyList<IAdvertisingSlot> slots, TimeSpan staggerDelay, TimeSpan minUpdateInterval, ILogger logger)
        {
            ArgumentOutOfRangeException.ThrowIfZero(slots.Count);

            _slots = slots;
            _staggerDelay = staggerDelay;
            _minUpdateInterval = minUpdateInterval;
            _logger = logger;
            _slotVersions = new long[slots.Count];

            // a set that becomes active late (start timeout) or whose start overlapped a change gets the newest data
            foreach (IAdvertisingSlot slot in slots)
            {
                slot.Activated += OnSlotActivated;
            }
        }

        /// <inheritdoc />
        public TimeSpan MinUpdateInterval => _minUpdateInterval;

        /// <inheritdoc />
        public async Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
        {
            long generation;
            CancellationTokenSource? previousTokenSource;
            var tokenSource = new CancellationTokenSource();

            lock (_dataLock)
            {
                if (_disposed)
                {
                    tokenSource.Dispose();
                    return;
                }

                _manufacturerId = manufacturerId;
                _latestData = rawData;
                _version++;
                _sentVersion = 0;
                _droppedSlots.Clear();
                Array.Clear(_slotVersions);
                _slotVersions[0] = _version;
                _advertisingInterval = advertisingIterval;
                _txPowerLevel = txPowerLevel;
                _firstSetStopped = false;
                _stopped = false;

                // publish the token source before anything is awaited: a stop that runs while the first set
                // starts can cancel the ramp-up of this start
                generation = ++_startGeneration;
                previousTokenSource = _rampUpTokenSource;
                _rampUpTokenSource = tokenSource;
            }

            // a start without a stop in between replaces the ramp-up of the old start
            previousTokenSource?.Cancel();

            // the gate orders this start against Stop: a stop cannot slip in between the check and the start
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsCurrent(generation))
                {
                    return;
                }

                // the first set must not wait for the extra ones, so connecting does not get slower
                await _slots[0].StartAsync(advertisingIterval, txPowerLevel, manufacturerId, rawData).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            if (_slots.Count == 1)
            {
                LogActiveSets();
                return;
            }

            lock (_dataLock)
            {
                // stopped, disposed or restarted while the first set was starting: no extra set may follow
                if (!IsCurrent(generation))
                {
                    return;
                }

                _rampUpTask = Task.Run(() => RampUpAsync(generation, advertisingIterval, txPowerLevel, tokenSource.Token));
            }
        }

        /// <inheritdoc />
        public async Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
        {
            long version;
            lock (_dataLock)
            {
                if (_stopped)
                {
                    return;
                }

                _manufacturerId = manufacturerId;
                _latestData = rawData;
                version = ++_version;
            }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ushort currentManufacturerId;
                byte[] currentData;
                long currentVersion;
                lock (_dataLock)
                {
                    // stopped meanwhile, or an earlier round already sent data that is at least as new
                    if (_stopped || _sentVersion >= version)
                    {
                        return;
                    }

                    currentManufacturerId = _manufacturerId;
                    currentData = _latestData;
                    currentVersion = _version;
                }

                await UpdateActiveSlotsAsync(currentManufacturerId, currentData, currentVersion).ConfigureAwait(false);

                lock (_dataLock)
                {
                    _sentVersion = currentVersion;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <inheritdoc />
        public async Task StopAdvertiseAsync()
        {
            CancellationTokenSource? tokenSource;
            Task rampUpTask;
            lock (_dataLock)
            {
                _stopped = true;
                _startGeneration++;     // a start or ramp-up in flight is superseded
                tokenSource = _rampUpTokenSource;
                rampUpTask = _rampUpTask;
                _rampUpTokenSource = null;
                _rampUpTask = Task.CompletedTask;
            }

            // no further set may start after this point
            tokenSource?.Cancel();

            // The gate waits for an update round, a restart of the first set or a start in flight; none of them
            // starts anything after it because they check the flag under the lock. Nothing is awaited under the lock.
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // one failing set must not keep the others running
                foreach (IAdvertisingSlot slot in _slots)
                {
                    try
                    {
                        await slot.StopAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Stopping an advertising set failed");
                    }
                }
            }
            finally
            {
                _gate.Release();
            }

            // the ramp-up ends at its next check (cancelled, stopped); only then the token source is released
            await rampUpTask.ConfigureAwait(false);
            tokenSource?.Dispose();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            CancellationTokenSource? tokenSource;
            lock (_dataLock)
            {
                _stopped = true;
                _disposed = true;
                _startGeneration++;
                tokenSource = _rampUpTokenSource;
                _rampUpTokenSource = null;
            }

            // not disposed here: the ramp-up task may still use the token
            tokenSource?.Cancel();

            foreach (IAdvertisingSlot slot in _slots)
            {
                slot.Activated -= OnSlotActivated;

                try
                {
                    slot.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Disposing an advertising set failed");
                }
            }
        }

        /// <summary>
        /// true if the start with this number is still the current one and the group is running.
        /// Must be called under <see cref="_dataLock"/>.
        /// </summary>
        private bool IsCurrent(long generation)
            => !_stopped && !_disposed && generation == _startGeneration;

        /// <summary>
        /// Starts the extra sets one after the other, each after the stagger delay, with the newest data.
        /// The first failure ends the ramp-up, the sets that work keep running.
        /// </summary>
        private async Task RampUpAsync(long generation, AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, CancellationToken token)
        {
            try
            {
                for (int i = 1; i < _slots.Count; i++)
                {
                    await Task.Delay(_staggerDelay, token).ConfigureAwait(false);

                    // same gate as the update rounds: the new set gets the newest data and misses no change
                    await _gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        token.ThrowIfCancellationRequested();

                        ushort manufacturerId;
                        byte[] data;
                        lock (_dataLock)
                        {
                            // decided right before the start: Stop sets the flag under this lock and then
                            // waits for the gate, so no set starts after a stop
                            if (!IsCurrent(generation))
                            {
                                break;
                            }

                            manufacturerId = _manufacturerId;
                            data = _latestData;
                            _slotVersions[i] = _version;
                        }

                        if (!await _slots[i].StartAsync(advertisingInterval, txPowerLevel, manufacturerId, data).ConfigureAwait(false))
                        {
                            _logger.LogWarning("Advertising set {Index} could not be started, continuing with fewer sets", i);
                            break;
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopped while starting: nothing more to start
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Starting the extra advertising sets failed, continuing with fewer sets");
            }

            LogActiveSets();
        }

        /// <summary>
        /// Sends the data to all sets at the same time, so the window in which sets carry old and new data
        /// is about one command time instead of one callback wait per set.
        /// </summary>
        private async Task UpdateActiveSlotsAsync(ushort manufacturerId, byte[] data, long version)
        {
            var updates = new List<Task>();

            for (int i = 0; i < _slots.Count; i++)
            {
                IAdvertisingSlot slot = _slots[i];

                if (i == 0)
                {
                    // the first set is always handed the update (it restarts itself after a failure)
                    updates.Add(UpdateFirstSlotAsync(slot, manufacturerId, data, version));
                }
                else if (slot.IsActive && !IsDropped(slot))
                {
                    // extra sets only while they run
                    updates.Add(UpdateExtraSlotAsync(i, manufacturerId, data, version));
                }
            }

            await Task.WhenAll(updates).ConfigureAwait(false);
        }

        /// <summary>
        /// true if the extra set failed an update and must not be used until the next start
        /// </summary>
        private bool IsDropped(IAdvertisingSlot slot)
        {
            lock (_dataLock)
            {
                return _droppedSlots.Contains(slot);
            }
        }

        /// <summary>
        /// Sends the data to a set. Never throws.
        /// </summary>
        /// <returns>false if the update failed; a callback timeout of the platform is not a failure</returns>
        private async Task<bool> TryUpdateAsync(int index, ushort manufacturerId, byte[] data, long version)
        {
            lock (_dataLock)
            {
                // from now on the set carries this data, or is stopped
                _slotVersions[index] = version;
            }

            try
            {
                return await _slots[index].UpdateAsync(manufacturerId, data).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Updating advertising set {Index} failed", index);
                return false;
            }
        }

        /// <summary>
        /// Stops a set that cannot be given the newest data, so it cannot keep an old telegram on air.
        /// Runs inside the task of that set only: the other sets are updated at the same time and are not delayed.
        /// The stop is bounded by the platform (callback timeout). Never throws.
        /// </summary>
        private async Task StopFailedSlotAsync(IAdvertisingSlot slot, int index)
        {
            try
            {
                await slot.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stopping the failed advertising set {Index} failed", index);
            }
        }

        /// <summary>
        /// Updates an extra set; if that fails the set is stopped and not used again until the next start.
        /// </summary>
        private async Task UpdateExtraSlotAsync(int index, ushort manufacturerId, byte[] data, long version)
        {
            if (await TryUpdateAsync(index, manufacturerId, data, version).ConfigureAwait(false))
            {
                return;
            }

            IAdvertisingSlot slot = _slots[index];
            lock (_dataLock)
            {
                _droppedSlots.Add(slot);
            }

            _logger.LogWarning("Advertising set {Index} failed to update and is stopped until the next start", index);
            await StopFailedSlotAsync(slot, index).ConfigureAwait(false);
        }

        /// <summary>
        /// Updates the first set. A failure is retried at once with the newest data (without waiting for a new
        /// change); if it still fails the set is stopped and started again by the next update round.
        /// </summary>
        private async Task UpdateFirstSlotAsync(IAdvertisingSlot slot, ushort manufacturerId, byte[] data, long version)
        {
            bool restart;
            lock (_dataLock)
            {
                restart = _firstSetStopped;
                _firstSetStopped = false;
            }

            if (restart)
            {
                // stopped after a failure: start it again with the data of this round
                await RestartFirstSlotAsync(slot, manufacturerId, data, version).ConfigureAwait(false);
                return;
            }

            for (int attempt = 0; ; attempt++)
            {
                if (await TryUpdateAsync(0, manufacturerId, data, version).ConfigureAwait(false))
                {
                    return;
                }

                if (attempt >= FirstSetRetries)
                {
                    break;
                }

                // take the newest data: a change that arrived during the failed attempt must not be lost
                lock (_dataLock)
                {
                    manufacturerId = _manufacturerId;
                    data = _latestData;
                    version = _version;
                }
            }

            _logger.LogWarning("The first advertising set failed to update and is stopped until the next update");
            lock (_dataLock)
            {
                _firstSetStopped = true;
            }

            await StopFailedSlotAsync(slot, 0).ConfigureAwait(false);
        }

        /// <summary>
        /// Starts the stopped first set again. Never throws.
        /// </summary>
        private async Task RestartFirstSlotAsync(IAdvertisingSlot slot, ushort manufacturerId, byte[] data, long version)
        {
            AdvertisingInterval advertisingInterval;
            TxPowerLevel txPowerLevel;
            lock (_dataLock)
            {
                // Stop sets the flag and then waits for the gate this round holds: a restart that begins after the
                // stop would leave a set running that nobody stops any more
                if (_stopped || _disposed)
                {
                    return;
                }

                _slotVersions[0] = version;
                advertisingInterval = _advertisingInterval;
                txPowerLevel = _txPowerLevel;
            }

            try
            {
                await slot.StartAsync(advertisingInterval, txPowerLevel, manufacturerId, data).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Restarting the first advertising set failed");
            }
        }

        /// <summary>
        /// Called when a set became active (possibly late). Brings it up to date in the background.
        /// </summary>
        private void OnSlotActivated(IAdvertisingSlot slot)
        {
            // called on a platform callback thread: never block it
            _ = Task.Run(() => CatchUpAsync(slot));
        }

        /// <summary>
        /// Gives a set that just became active the newest data if it was started with older data: its start
        /// overlapped a change, or its start callback arrived after the timeout, so the update rounds skipped it.
        /// Without this the old telegram would stay on air until the next change. Never throws.
        /// </summary>
        private async Task CatchUpAsync(IAdvertisingSlot slot)
        {
            try
            {
                int index = _slots.ToList().IndexOf(slot);

                // same gate as the update rounds: no round can overtake this update
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    ushort manufacturerId;
                    byte[] data;
                    long version;
                    lock (_dataLock)
                    {
                        if (_stopped || _disposed || _droppedSlots.Contains(slot) || _slotVersions[index] >= _version)
                        {
                            return;
                        }

                        manufacturerId = _manufacturerId;
                        data = _latestData;
                        version = _version;
                    }

                    if (index == 0)
                    {
                        await UpdateFirstSlotAsync(slot, manufacturerId, data, version).ConfigureAwait(false);
                    }
                    else
                    {
                        await UpdateExtraSlotAsync(index, manufacturerId, data, version).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bringing a late advertising set up to date failed");
            }
        }

        /// <summary>
        /// Logs how many of the requested sets are really running.
        /// </summary>
        private void LogActiveSets()
        {
            _logger.LogInformation("{Active} of {Total} advertising sets active", _slots.Count(s => s.IsActive), _slots.Count);
        }
    }
}
