using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// Distributes the telegrams of many advertising devices ("streams") over the advertising sets that the
    /// platform provides. The number of usable sets is unknown in advance and can change, so it is found out at
    /// runtime: the shaper starts one set per stream until a start fails, and probes again later.
    /// <para>
    /// As long as there are not more streams than sets every stream owns a set and a changed telegram is replaced
    /// in place at once. Otherwise the sets are multiplexed over the streams.
    /// </para>
    /// <para>
    /// Threading: the scheduling is <see cref="TickAsync"/>, one short round that only decides and never waits for a
    /// set. Slot operations (start, update) run on their own and publish their result when they complete: a slow or
    /// hanging set is only "busy" and never delays the other sets. A busy set never gets a second operation, the newest
    /// data is handed over when the operation is complete. At most one start is in flight. The pump task runs the rounds,
    /// the tests call them directly with a controllable <see cref="TimeProvider"/>. State is only changed under
    /// <see cref="_lock"/> (short, no awaits).
    /// </para>
    /// <para>
    /// Safety invariant: no set keeps an old telegram on air. A set whose start or update failed is stopped and
    /// disposed (a start callback that arrives late is stopped by the slot itself) and the stream is queued again.
    /// A set that has no owner any more is given to another stream or stopped.
    /// </para>
    /// </summary>
    public sealed class AdvertisingShaper : IDisposable, IAdvertisingShaperDiagnostics
    {
        private readonly Func<IAdvertisingSlot?> _slotFactory;
        private readonly AdvertisingShaperOptions _options;
        private readonly TimeProvider _time;
        private readonly ILogger _logger;
        private readonly bool _runPump;
        private readonly bool _offloadSlotCalls;

        /// <summary>
        /// protects all fields below and the state of the streams and slots
        /// </summary>
        private readonly object _lock = new();

        /// <summary>
        /// streams that are started (and not yet released after a stop)
        /// </summary>
        private readonly List<AdvertisingStream> _streams = new();

        /// <summary>
        /// the running sets; only the scheduling round and the completion of a start add or remove entries
        /// </summary>
        private readonly List<SlotState> _slots = new();

        /// <summary>
        /// makes sure that only one scheduling round runs at a time
        /// </summary>
        private readonly SemaphoreSlim _tickGate = new(1, 1);

        /// <summary>
        /// wakes the pump (a stream changed, an operation completed, ...); counts at most one
        /// </summary>
        private readonly SemaphoreSlim _wake = new(0, 1);

        private CancellationTokenSource _pumpCancellation = new();
        private Task _pumpTask = Task.CompletedTask;
        private bool _pumpRunning;
        private bool _disposed;

        /// <summary>
        /// completed when a round ended and no start is in flight, awaited (bounded) by the start of the first stream
        /// </summary>
        private TaskCompletionSource _settled = NewSignal();

        private bool _startInFlight;                // a set is being started (at most one)
        private IAdvertisingSlot? _pendingStartSlot; // the set that is being started, so Dispose can stop it
        private int _limit = int.MaxValue;          // number of sets that could be started at most (unknown = max)
        private long _nextStart;                    // earliest time for the next start of a set (short delays after a lost or failed set)
        private long _nextProbe;                    // earliest time for the next start ABOVE the known limit (back-off of the probes)
        private TimeSpan _probeDelay;               // current back-off of the probe attempts (at least one set runs)
        private TimeSpan _noSetDelay;               // current retry delay while no set runs at all
        private int _setCount = -1;                 // number of running sets at the last log message
        private bool _multiplexing;                 // true while there are more streams than sets
        private bool _overloaded;                   // true while even fair rotation exceeds the repeat budget

        // diagnostics counters (under the lock)
        private long _setsStarted;
        private long _startFailures;
        private string? _lastStartFailure;
        private DateTimeOffset? _lastStartFailureAt;
        private long _setsLost;
        private long _updatesDone;
        private long _updatesFailed;
        private long _timeoutsOfRemovedSlots;       // callback timeouts of sets that do not exist any more
        private readonly MaxTimer _syncUpdate = new(), _syncStart = new(), _syncStop = new(), _round = new(), _timerLateness = new(), _heartbeatLateness = new();
        private bool _heartbeatRunning;             // the heartbeat task runs (one at most)
        private int _gcBase0, _gcBase1, _gcBase2;   // garbage collection counts at the last counter reset
        private TimeSpan _gcPauseBase;              // total garbage collection pause at the last counter reset
        private long _timeoutBaseline;              // value of the timeout total at the last counter reset

        /// <summary>
        /// Creates the shaper.
        /// </summary>
        /// <param name="slotFactory">creates a new, not yet started set; null if the platform cannot create one</param>
        /// <param name="options">tunable values</param>
        /// <param name="logger">logger; only changes (set limit, mode, overload) are logged, never single telegrams</param>
        /// <param name="timeProvider">time source, the system time if null</param>
        /// <param name="runPump">false in tests that drive <see cref="TickAsync"/> themselves</param>
        /// <param name="offloadSlotCalls">true (production): every call of a slot starts on a thread-pool thread, because its synchronous part
        /// (a binder call on Android) can block and must never hold up the scheduling round of the other sets;
        /// false in tests that need the fake sets to complete inside the round</param>
        public AdvertisingShaper(Func<IAdvertisingSlot?> slotFactory, AdvertisingShaperOptions options, ILogger logger, TimeProvider? timeProvider = null, bool runPump = true, bool offloadSlotCalls = true)
        {
            _slotFactory = slotFactory;
            _options = options;
            _logger = logger;
            _time = timeProvider ?? TimeProvider.System;
            _runPump = runPump;
            _offloadSlotCalls = offloadSlotCalls;
            (_gcBase0, _gcBase1, _gcBase2, _gcPauseBase) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());
            _probeDelay = options.InitialProbeDelay;
            _noSetDelay = options.RestartDelay;
        }

        /// <summary>
        /// Creates a stream, the advertiser of one device (handler). It does nothing until it is started.
        /// </summary>
        public IBluetoothLEAdvertiserDevice CreateStream() => new AdvertisingStream(this);

        /// <summary>
        /// Stops all sets (also one that is just starting) and ends the pump. Never blocks. Safe to call several times.
        /// </summary>
        public void Dispose()
        {
            List<IAdvertisingSlot> slots;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                slots = _slots.Select(s => s.Slot).ToList();
                if (_pendingStartSlot != null)
                {
                    slots.Add(_pendingStartSlot);
                }

                _slots.Clear();
                foreach (AdvertisingStream stream in _streams)
                {
                    stream.Slot = null;
                    stream.CompleteStop();
                    stream.CompleteHold();
                }

                _streams.Clear();
                _settled.TrySetResult();
            }

            _pumpCancellation.Cancel();

            // disposing a slot stops its set without waiting
            foreach (IAdvertisingSlot slot in slots)
            {
                TryDispose(slot);
            }
        }

        /// <summary>
        /// One scheduling round: drops lost and surplus sets, begins a start if one is missing, hands data to the sets that are
        /// not busy, releases streams that finished stopping. It does not wait for any set.
        /// </summary>
        /// <returns>the time until the next round is needed (infinite if only a change can make one necessary)</returns>
        public async Task<TimeSpan> TickAsync()
        {
            await _tickGate.WaitAsync().ConfigureAwait(false);
            long roundStart = Stopwatch.GetTimestamp();
            try
            {
                RemoveLostAndSurplusSlots();
                BeginStartIfNeeded();

                // before the planning: a set whose hold is over may be given away in this very round
                CompleteFinishedHolds();

                // launch the operations outside the lock; each one publishes its own result
                foreach (Operation operation in PlanOperations())
                {
                    _ = RunOperationAsync(operation);
                }

                ReleaseStoppedStreams();
                RemoveLostAndSurplusSlots();
                SignalSettled();

                lock (_lock)
                {
                    ResetIdleState();
                    return NextDelay();
                }
            }
            finally
            {
                RecordTiming(_round, roundStart);
                _tickGate.Release();
            }
        }

        /// <summary>
        /// Forgets the delays of the last session when nothing is left (no stream, no set, no start): a new session must
        /// not wait for a back-off that earlier failures have grown. The learned set limit is kept, it is a property of
        /// the phone (under the lock).
        /// </summary>
        private void ResetIdleState()
        {
            if (_streams.Count == 0 && _slots.Count == 0 && !_startInFlight)
            {
                _nextStart = _nextProbe = 0;
                _probeDelay = _options.InitialProbeDelay;
                _noSetDelay = _options.RestartDelay;
            }
        }

        // ------------------------------------------------------------------ pump

        /// <summary>
        /// Starts the pump if it is not running. Called under the lock when a stream starts.
        /// </summary>
        private void EnsurePump()
        {
            if (!_runPump || _pumpRunning || _disposed)
            {
                return;
            }

            _pumpRunning = true;
            if (!_heartbeatRunning)
            {
                _heartbeatRunning = true;
                _ = Task.Run(() => HeartbeatAsync(_pumpCancellation.Token));
            }

            Task previous = _pumpTask;
            CancellationToken token = _pumpCancellation.Token;
            _pumpTask = Task.Run(() => PumpAsync(previous, token));
        }

        /// <summary>
        /// Runs scheduling rounds as long as there are streams or sets. A new pump first waits for the end of the old one,
        /// so a stop and a quick restart never run two pumps on the same sets.
        /// </summary>
        private async Task PumpAsync(Task previous, CancellationToken token)
        {
            await previous.ConfigureAwait(false);

            while (!token.IsCancellationRequested)
            {
                TimeSpan delay;
                try
                {
                    delay = await TickAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Advertising shaper: scheduling round failed");
                    delay = TimeSpan.FromMilliseconds(100);
                }

                lock (_lock)
                {
                    if (_streams.Count == 0 && _slots.Count == 0 && !_startInFlight)
                    {
                        _pumpRunning = false;
                        return;
                    }
                }

                try
                {
                    long waitStart = Stopwatch.GetTimestamp();
                    bool woken = await _wake.WaitAsync(delay, token).ConfigureAwait(false);
                    if (!woken && delay != Timeout.InfiniteTimeSpan)
                    {
                        // the timer ran out: how much later than requested?
                        RecordValue(_timerLateness, Math.Max(Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds - delay.TotalMilliseconds, 0));
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            lock (_lock)
            {
                _pumpRunning = false;
            }
        }

        /// <summary>
        /// Diagnostics: a small periodic task whose lateness shows how long the timer and the thread pool of the process
        /// delay a continuation. Runs as long as the pump runs.
        /// </summary>
        private async Task HeartbeatAsync(CancellationToken token)
        {
            const int PeriodMs = 100;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    long start = Stopwatch.GetTimestamp();
                    await Task.Delay(PeriodMs, token).ConfigureAwait(false);
                    RecordValue(_heartbeatLateness, Math.Max(Stopwatch.GetElapsedTime(start).TotalMilliseconds - PeriodMs, 0));

                    lock (_lock)
                    {
                        if (!_pumpRunning)
                        {
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // the shaper is disposed
            }
            finally
            {
                lock (_lock)
                {
                    _heartbeatRunning = false;
                }
            }
        }

        /// <summary>
        /// Wakes the pump for an immediate round.
        /// </summary>
        private void Wake()
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // a wake-up is pending already
            }
        }

        /// <summary>
        /// Completes the signal the start of the first stream waits for, if no start is in flight.
        /// </summary>
        private void SignalSettled()
        {
            lock (_lock)
            {
                if (!_startInFlight)
                {
                    _settled.TrySetResult();
                    _settled = NewSignal();
                }
            }
        }

        /// <summary>
        /// Waits until the shaper has settled but not longer than <see cref="AdvertisingShaperOptions.StartAttemptWait"/>:
        /// a slow start continues in the background.
        /// </summary>
        private async Task WaitSettledAsync(Task settled)
        {
            try
            {
                await settled.WaitAsync(_options.StartAttemptWait, _time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // the start goes on in the background
            }
        }

        // ------------------------------------------------------------------ sets

        /// <summary>
        /// Removes sets that were lost and sets that are not needed (more sets than streams) and stops them in the background.
        /// Only free sets that are not busy are surplus, so no stream loses its set.
        /// </summary>
        private void RemoveLostAndSurplusSlots()
        {
            List<SlotState> removed = new();
            lock (_lock)
            {
                foreach (SlotState slotState in _slots.Where(s => s.Lost).ToList())
                {
                    Detach(slotState);
                    _slots.Remove(slotState);
                    removed.Add(slotState);
                    _nextStart = Math.Max(_nextStart, Now() + Ticks(_options.RestartDelay));
                    _setsLost++;
                    _logger.LogWarning("Advertising shaper: an advertising set was lost");
                }

                int wanted = Math.Min(_streams.Count, _options.MaxSets);
                foreach (SlotState slotState in _slots.Where(s => s.Owner == null && !s.Busy).ToList())
                {
                    if (_slots.Count <= wanted)
                    {
                        break;
                    }

                    _slots.Remove(slotState);
                    removed.Add(slotState);
                }

                // fewer sets allowed than running (the maximum was lowered): take sets away from their streams, the ones whose
                // dwell ended first; a stream that did not have its dwell yet is queued again
                long now = Now();
                foreach (SlotState slotState in _slots.Where(s => s.Owner != null && !s.Busy).OrderBy(s => s.DwellEnd).ToList())
                {
                    if (_slots.Count <= wanted)
                    {
                        break;
                    }

                    AdvertisingStream owner = slotState.Owner!;
                    owner.Slot = null;
                    owner.WithoutSlotSince = now;
                    if (now < slotState.DwellEnd)
                    {
                        owner.SettledVersion = -1;
                    }

                    slotState.Owner = null;
                    _slots.Remove(slotState);
                    removed.Add(slotState);
                }

                LogSetCount();
            }

            foreach (SlotState slotState in removed)
            {
                _ = DiscardSlotAsync(slotState.Slot);
            }
        }

        /// <summary>
        /// Begins to start one more set if there is a stream without a set and no free set for it, the limit allows it, the
        /// probe delay has passed and no other start is in flight. The start runs on its own, so it never holds up the
        /// other sets.
        /// </summary>
        private void BeginStartIfNeeded()
        {
            AdvertisingStream stream;
            long version;
            byte[] data;
            ushort manufacturerId;
            long changedAt;
            bool probe;
            int runningSets;
            lock (_lock)
            {
                long now = Now();
                int wanted = Math.Min(_streams.Count, _options.MaxSets);
                int freeSlots = _slots.Count(s => s.Owner == null && !s.Busy);
                AdvertisingStream? candidate = !_startInFlight && !_disposed && _slots.Count < wanted && now >= StartDue()
                    ? OrderCandidates(_streams.Where(s => s.Slot == null && !s.Assigning), SelectPinned(now), now).Skip(freeSlots).FirstOrDefault()
                    : null;
                if (candidate == null)
                {
                    return;
                }

                stream = candidate;

                // While the set limit is known the start is a probe that is likely to fail, perhaps slowly. The stream it
                // is made for stays in the rotation meanwhile (it is not "assigning"), otherwise it would be silent for
                // the whole answer time, which is dangerous when it is the only stream that waits for a set.
                probe = IsProbe();
                runningSets = _slots.Count;
                stream.Assigning = !probe;
                (version, data, manufacturerId, changedAt) = (stream.Version, stream.Data, stream.ManufacturerId, stream.ChangedAt);
                _startInFlight = true;
            }

            _ = StartSlotAsync(stream, version, data, manufacturerId, changedAt, probe, runningSets);
        }

        /// <summary>
        /// Starts a new set with the data of a stream. A failed start with no running set is retried after a short delay
        /// (nothing to protect, the limit is not worth learning); a failed start with running sets is the discovery of the
        /// set limit and backs off.
        /// </summary>
        private async Task StartSlotAsync(AdvertisingStream stream, long version, byte[] data, ushort manufacturerId, long changedAt, bool probe, int runningSets)
        {
            IAdvertisingSlot? slot = null;
            bool started = false;
            try
            {
                // creating the slot may already talk to the platform: off the scheduling round
                slot = _offloadSlotCalls ? await Task.Run(_slotFactory).ConfigureAwait(false) : _slotFactory();
                if (slot != null)
                {
                    lock (_lock)
                    {
                        _pendingStartSlot = slot;
                    }

                    IAdvertisingSlot startingSlot = slot;
                    started = await TryAsync(
                        () => startingSlot.StartAsync(stream.Interval, stream.TxPower, manufacturerId, data),
                        "start",
                        _options.StartTimeout + _options.SlotOperationTimeout).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Advertising shaper: creating an advertising set failed");
            }

            string? failure = started ? null : slot?.LastFailure ?? (slot == null ? "no set could be created" : "no start callback in time");
            if (!started && slot != null)
            {
                // also stops a start callback that arrives late
                await DiscardSlotAsync(slot).ConfigureAwait(false);
            }

            lock (_lock)
            {
                _pendingStartSlot = null;
                _startInFlight = false;

                // a probe did not take the stream out of the rotation, so a takeover may be running for it now
                if (!probe)
                {
                    stream.Assigning = false;
                }

                if (_disposed)
                {
                    if (started)
                    {
                        TryDispose(slot!);
                    }
                }
                else if (started)
                {
                    try
                    {
                        AddStartedSlot(slot!, stream, version, data, manufacturerId, changedAt);
                    }
                    catch (Exception ex)
                    {
                        // never leave a running set that the shaper does not know
                        _logger.LogError(ex, "Advertising shaper: booking a started advertising set failed");
                        _slots.RemoveAll(s => s.Slot == slot);
                        TryDispose(slot!);
                    }
                }
                else
                {
                    _startFailures++;
                    _lastStartFailure = failure;
                    _lastStartFailureAt = _time.GetUtcNow();
                    OnStartFailed(probe, runningSets);
                }
            }

            SignalSettled();
            Wake();
        }

        /// <summary>
        /// Books a started set and gives it to the stream it was started for (under the lock).
        /// </summary>
        private void AddStartedSlot(IAdvertisingSlot slot, AdvertisingStream stream, long version, byte[] data, ushort manufacturerId, long changedAt)
        {
            SlotState slotState = new(slot);
            _setsStarted++;
            SubscribeLost(slot, slotState);

            _probeDelay = _options.InitialProbeDelay;
            _noSetDelay = _options.RestartDelay;
            if (_slots.Count + 1 > _limit)
            {
                SetLimit(int.MaxValue); // more sets than assumed: the limit is not known any more
            }

            // initial stagger: the dwell ends of the sets are spread evenly over one dwell, so a waiting stream
            // never has to wait for all sets at once
            int index = _slots.Count;
            int wanted = Math.Min(_streams.Count, _options.MaxSets);
            _slots.Add(slotState);
            LogSetCount();
            Publish(new Operation(slotState, stream, version, data, manufacturerId, changedAt, OperationKind.Takeover | OperationKind.ResetDwell), true, Now());
            if (slotState.Owner != null)
            {
                slotState.DwellEnd += Ticks(Dwell) * index / Math.Max(wanted, 1);
            }
        }

        /// <summary>
        /// Marks the set as lost when its slot reports that the platform dropped it.
        /// </summary>
        private void SubscribeLost(IAdvertisingSlot slot, SlotState slotState)
        {
            slot.Lost += _ =>
            {
                slotState.Lost = true;
                Wake();
            };
        }

        /// <summary>
        /// true if a start now would create a set above the known limit (a probe, which follows the probe back-off).
        /// A start below the limit only follows the short restart delays (under the lock).
        /// </summary>
        private bool IsProbe() => _slots.Count >= _limit;

        /// <summary>
        /// Earliest time for the next start of a set: the short delays always apply, the probe back-off only to a probe
        /// (under the lock).
        /// </summary>
        private long StartDue() => IsProbe() ? Math.Max(_nextStart, _nextProbe) : _nextStart;

        /// <summary>
        /// Sets the time of the next attempt after a failed start (under the lock).
        /// </summary>
        /// <param name="probe">true if the failed start was above the known limit</param>
        /// <param name="runningSets">number of sets that ran when the start began: the platform refused set number
        /// runningSets + 1, even if sets were lost while the start was waiting for its answer</param>
        private void OnStartFailed(bool probe, int runningSets)
        {
            if (_slots.Count == 0)
            {
                _nextStart = Now() + Ticks(_noSetDelay);
                _noSetDelay = TimeSpan.FromTicks(Math.Min(_noSetDelay.Ticks * 2, _options.MaxNoSetRetryDelay.Ticks));
                return;
            }

            // A start below the limit that fails (the platform has not released the old sets yet, another app uses sets)
            // lowers the limit to the running sets. The next start is then a probe; it starts with the short back-off,
            // not with the one that earlier failed probes have grown.
            if (!probe)
            {
                _probeDelay = _options.InitialProbeDelay;
            }

            SetLimit(runningSets);
            _nextProbe = Now() + Ticks(_probeDelay);
            _probeDelay = TimeSpan.FromTicks(Math.Min(_probeDelay.Ticks * 2, _options.MaxProbeDelay.Ticks));
        }

        /// <summary>
        /// Stops a set that is not wanted any more and disposes it. Never throws.
        /// </summary>
        private async Task DiscardSlotAsync(IAdvertisingSlot slot)
        {
            lock (_lock)
            {
                _timeoutsOfRemovedSlots += slot.CallbackTimeouts;
            }

            await TryAsync(async () =>
            {
                await slot.StopAsync().ConfigureAwait(false);
                return true;
            }, "stop").ConfigureAwait(false);

            TryDispose(slot);
        }

        /// <summary>
        /// Disposes a slot, never throws.
        /// </summary>
        private void TryDispose(IAdvertisingSlot slot)
        {
            try
            {
                slot.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Advertising shaper: disposing an advertising set failed");
            }
        }

        /// <summary>
        /// Calls a slot operation and measures how long its synchronous part takes (until it returns its task).
        /// </summary>
        private Task<bool> Timed(Func<Task<bool>> operation, string name)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                return operation();
            }
            finally
            {
                RecordTiming(name switch { "update" => _syncUpdate, "start" => _syncStart, _ => _syncStop }, start);
            }
        }

        /// <summary>
        /// Records the time since <paramref name="start"/> (a Stopwatch timestamp) in a maximum timer.
        /// </summary>
        private void RecordTiming(MaxTimer timer, long start) => RecordValue(timer, Stopwatch.GetElapsedTime(start).TotalMilliseconds);

        /// <summary>
        /// Records a value in a maximum timer.
        /// </summary>
        private void RecordValue(MaxTimer timer, double milliseconds)
        {
            lock (_lock)
            {
                timer.Record(milliseconds, _time.GetUtcNow());
            }
        }

        /// <summary>
        /// Runs a slot operation with a timeout and turns every failure into false.
        /// </summary>
        private async Task<bool> TryAsync(Func<Task<bool>> operation, string name, TimeSpan? timeout = null)
        {
            try
            {
                // the synchronous part of the call runs on a pool thread, so a blocking call holds up nothing but its own set
                Task<bool> call = _offloadSlotCalls ? Task.Run(() => Timed(operation, name)) : Timed(operation, name);
                return await call.WaitAsync(timeout ?? _options.SlotOperationTimeout, _time).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Advertising shaper: operation '{Operation}' of an advertising set failed", name);
                return false;
            }
        }

        /// <summary>
        /// Remembers a changed set limit and logs it.
        /// </summary>
        private void SetLimit(int limit)
        {
            if (limit != _limit)
            {
                _limit = limit;
                _logger.LogInformation("Advertising shaper: set limit is {Limit}", limit == int.MaxValue ? "unknown" : limit);
            }
        }

        /// <summary>
        /// Logs the number of running sets when it changed.
        /// </summary>
        private void LogSetCount()
        {
            if (_setCount != _slots.Count)
            {
                _setCount = _slots.Count;
                _logger.LogInformation("Advertising shaper: {Count} advertising set(s) running", _slots.Count);
            }
        }

        /// <summary>
        /// Takes the set away from its owner, which has to be queued again (its data is not on air any more).
        /// </summary>
        private void Detach(SlotState slotState)
        {
            AdvertisingStream? owner = slotState.Owner;
            slotState.Owner = null;
            if (owner != null)
            {
                owner.Slot = null;
                owner.WithoutSlotSince = Now();
                owner.HandedVersion = owner.SettledVersion = -1;
            }
        }

        // ------------------------------------------------------------------ planning

        /// <summary>
        /// Decides which data goes to which set in this round and marks these sets busy (under the lock).
        /// <list type="number">
        /// <item>Pinned streams keep their set; a changed one is replaced in place at once.</item>
        /// <item>All other sets rotate over the remaining streams. A set whose dwell has elapsed (or that is free)
        /// takes the head of the queue (<see cref="OrderCandidates"/>). A set whose owner waits for
        /// <see cref="IBluetoothLEAdvertiserDevice.KeepOnAirAsync"/> is not taken away before that time is over.</item>
        /// <item>The data of a stream that sits on a set whose dwell has not elapsed yet is replaced in place, but the
        /// dwell is not restarted, so a changing stream cannot keep a set to itself.</item>
        /// </list>
        /// A busy set (operation in flight) is skipped, its stream gets the newest data when the operation completed.
        /// </summary>
        private List<Operation> PlanOperations()
        {
            List<Operation> operations = new();
            lock (_lock)
            {
                long now = Now();
                HashSet<AdvertisingStream> pinned = SelectPinned(now);
                LogMode();
                SetOverloaded(IsOverloaded(pinned, now));

                foreach (AdvertisingStream stream in _streams.Where(s => s.Slot != null && !s.Slot.Busy && pinned.Contains(s) && s.HandedVersion != s.Version))
                {
                    operations.Add(new Operation(stream.Slot!, stream, stream.Version, stream.Data, stream.ManufacturerId, stream.ChangedAt, OperationKind.ResetDwell));
                }

                Queue<AdvertisingStream> queue = new(OrderCandidates(_streams.Where(s => s.Slot == null && !s.Assigning), pinned, now));
                IEnumerable<SlotState> rotatingSlots = _slots
                    .Where(s => !s.Busy && (s.Owner == null || !pinned.Contains(s.Owner)))
                    .OrderBy(s => s.Owner == null ? long.MinValue : s.DwellEnd);

                foreach (SlotState slotState in rotatingSlots)
                {
                    AdvertisingStream? owner = slotState.Owner;
                    if ((owner == null || (now >= slotState.DwellEnd && !owner.IsHolding(now))) && queue.Count > 0)
                    {
                        AdvertisingStream next = queue.Dequeue();
                        operations.Add(new Operation(slotState, next, next.Version, next.Data, next.ManufacturerId, next.ChangedAt, OperationKind.Takeover | OperationKind.ResetDwell));
                    }
                    else if (owner != null && owner.HandedVersion != owner.Version)
                    {
                        operations.Add(new Operation(slotState, owner, owner.Version, owner.Data, owner.ManufacturerId, owner.ChangedAt, OperationKind.InPlace));
                    }
                }

                foreach (Operation operation in operations)
                {
                    operation.Slot.Busy = true;
                    if (operation.Kind.HasFlag(OperationKind.Takeover))
                    {
                        operation.Stream.Assigning = true;
                    }
                }
            }

            return operations;
        }

        /// <summary>
        /// Selects the streams that keep a set of their own (pure, under the lock).
        /// With not more streams than sets that is every stream. Otherwise it is the k most recently changed streams
        /// (hot streams, changed within the hot window), with the largest k for which the remaining streams still meet the
        /// repeat budget on the remaining sets: ceil((N-k)/(S-k)) dwells. At least one set always rotates.
        /// </summary>
        private HashSet<AdvertisingStream> SelectPinned(long now)
        {
            int streams = _streams.Count;
            int slots = _slots.Count;
            if (streams <= slots)
            {
                return new HashSet<AdvertisingStream>(_streams);
            }

            if (slots == 0)
            {
                return new HashSet<AdvertisingStream>();
            }

            // hot streams, most recently changed first
            long hotWindow = Ticks(_options.HotWindow);
            List<AdvertisingStream> hot = _streams.Where(s => now - s.ChangedAt < hotWindow).OrderByDescending(s => s.ChangedAt).ToList();

            for (int pins = Math.Min(hot.Count, slots - 1); pins >= 1; pins--)
            {
                if (MeetsBudget(streams - pins, slots - pins))
                {
                    return new HashSet<AdvertisingStream>(hot.Take(pins));
                }
            }

            return new HashSet<AdvertisingStream>();
        }

        /// <summary>
        /// true if even the fair rotation (no pins) over the final number of sets exceeds the repeat budget (pure).
        /// The number of sets is final when the growth is not pending.
        /// </summary>
        private bool IsOverloaded(HashSet<AdvertisingStream> pinned, long now)
        {
            int streams = _streams.Count;
            int slots = _slots.Count;
            // final: all wanted sets run, a probe is not due yet, or the limit of the platform is known (a probe may then fail again)
            bool final = slots >= Math.Min(streams, _options.MaxSets) || now < StartDue() || _limit != int.MaxValue;

            return pinned.Count == 0 && streams > slots && slots > 0 && final && !MeetsBudget(streams, slots);
        }

        /// <summary>
        /// true if rotating the streams over the sets repeats every stream within the repeat budget.
        /// </summary>
        private bool MeetsBudget(int streams, int sets)
            => (streams + sets - 1) / sets * Dwell <= _options.RepeatBudget;

        /// <summary>
        /// Logs when the shaper enters or leaves the overload state (fair rotation exceeds the repeat budget).
        /// </summary>
        private void SetOverloaded(bool overloaded)
        {
            if (overloaded == _overloaded)
            {
                return;
            }

            _overloaded = overloaded;
            if (overloaded)
            {
                _logger.LogWarning("Advertising shaper overloaded: {Streams} streams on {Sets} set(s) cannot be repeated within {Budget} ms", _streams.Count, _slots.Count, _options.RepeatBudget.TotalMilliseconds);
            }
            else
            {
                _logger.LogInformation("Advertising shaper: no longer overloaded");
            }
        }

        /// <summary>
        /// Logs a change between "one set per stream" and multiplexing (under the lock).
        /// </summary>
        private void LogMode()
        {
            bool multiplexing = _streams.Count > _slots.Count && _slots.Count > 0;
            if (multiplexing != _multiplexing)
            {
                _multiplexing = multiplexing;
                _logger.LogInformation("Advertising shaper: {Streams} stream(s) on {Sets} set(s): {Mode}", _streams.Count, _slots.Count, multiplexing ? "multiplexing" : "one set per stream");
            }
        }

        /// <summary>
        /// Orders the streams without a set: the one that should get a set first comes first.
        /// Pinned streams first, then overdue streams (not on air for longer than the overdue time, oldest air first),
        /// then changed streams (oldest change first), then the rest (oldest air first). The overdue rule prevents that
        /// a stream that changes without end starves the others.
        /// </summary>
        private IEnumerable<AdvertisingStream> OrderCandidates(IEnumerable<AdvertisingStream> streams, HashSet<AdvertisingStream> pinned, long now)
        {
            long overdueAfter = Ticks(_options.OverdueAfter);

            return streams.OrderBy(s => pinned.Contains(s) ? 0 : 1)
                .ThenBy(s => now - s.LastAirStart > overdueAfter ? 0 : s.Version != s.SettledVersion ? 1 : 2)
                .ThenBy(s => now - s.LastAirStart > overdueAfter || s.Version == s.SettledVersion ? s.LastAirStart : s.ChangedAt);
        }

        // ------------------------------------------------------------------ execution

        /// <summary>
        /// Hands the data to one set and publishes the result. A set whose update failed is stopped and dropped: it
        /// must not keep an old telegram on air. Runs on its own, the round does not wait for it.
        /// </summary>
        private async Task RunOperationAsync(Operation operation)
        {
            IAdvertisingSlot slot = operation.Slot.Slot;
            bool success = await TryAsync(() => slot.UpdateAsync(operation.ManufacturerId, operation.Data), "update").ConfigureAwait(false);

            // the dwell starts now, when the operation is complete, not when it was requested
            long completedAt = Now();

            if (!success)
            {
                await DiscardSlotAsync(slot).ConfigureAwait(false);
            }

            lock (_lock)
            {
                operation.Slot.Busy = false;
                operation.Stream.Assigning = false;
                if (!success)
                {
                    _updatesFailed++;
                }
                else
                {
                    _updatesDone++;
                }

                Publish(operation, success, completedAt);
            }

            Wake();
        }

        /// <summary>
        /// Books the result of an operation (under the lock).
        /// </summary>
        private void Publish(Operation operation, bool success, long completedAt)
        {
            SlotState slotState = operation.Slot;
            AdvertisingStream stream = operation.Stream;

            if (!_slots.Contains(slotState))
            {
                return; // the set was lost or removed while the operation was running
            }

            if (!success)
            {
                Detach(slotState);
                _slots.Remove(slotState);
                stream.HandedVersion = stream.SettledVersion = -1;
                _nextStart = Math.Max(_nextStart, completedAt + Ticks(_options.RestartDelay));
                LogSetCount();
                return;
            }

            if (operation.Kind.HasFlag(OperationKind.Takeover) && slotState.Owner != null)
            {
                // the previous owner had its dwell on the set; its data stays valid and it queues for its next turn
                slotState.Owner.Slot = null;
                slotState.Owner.WithoutSlotSince = completedAt;
                slotState.Owner = null;
            }

            if (!stream.Registered)
            {
                // the stream went away meanwhile: nobody owns the data on the set, the next round frees or reuses it
                slotState.Owner = null;
                return;
            }

            if (stream.Slot != null && stream.Slot != slotState)
            {
                // never leave a second set owned by the stream: the old set is freed and given away or stopped
                stream.Slot.Owner = null;
                stream.Slot = null;
            }

            stream.RecordHandOver(operation, completedAt, _time);
            slotState.RememberStart(stream, operation);
            slotState.Owner = stream;
            stream.Slot = slotState;
            stream.HandedVersion = operation.Version;
            stream.HandedAt = completedAt;
            stream.LastAirStart = completedAt;

            if (operation.Kind.HasFlag(OperationKind.ResetDwell))
            {
                slotState.DwellEnd = completedAt + Ticks(Dwell);
                stream.SettledVersion = operation.Version;
            }
            else if (completedAt + Ticks(Dwell) <= slotState.DwellEnd)
            {
                // replaced in place without restarting the dwell: the new bytes only count as settled if the
                // remaining dwell is long enough for them, otherwise the stream is queued again
                stream.SettledVersion = operation.Version;
            }
        }

        /// <summary>
        /// Releases streams that are stopping and whose last telegram had its dwell on air (or whose time ran out).
        /// </summary>
        private void ReleaseStoppedStreams()
        {
            lock (_lock)
            {
                long now = Now();
                bool noSetToWaitFor = _slots.Count == 0 && !_startInFlight;
                foreach (AdvertisingStream stream in _streams.Where(s => s.Stopping).ToList())
                {
                    bool aired = stream.HandedVersion == stream.Version && stream.SettledVersion == stream.Version
                        && now >= stream.HandedAt + Ticks(Dwell);
                    if (aired || noSetToWaitFor || now >= stream.StopDeadline)
                    {
                        Unregister(stream);
                    }
                }
            }
        }

        /// <summary>
        /// Completes the waits of <see cref="IBluetoothLEAdvertiserDevice.KeepOnAirAsync"/> whose data has been on a set
        /// long enough, and those that can never be satisfied because no set exists (under the lock).
        /// </summary>
        private void CompleteFinishedHolds()
        {
            lock (_lock)
            {
                long now = Now();
                bool noSetToWaitFor = _slots.Count == 0 && !_startInFlight;
                foreach (AdvertisingStream stream in _streams.Where(s => s.HasHold))
                {
                    if (noSetToWaitFor || stream.HoldIsOver(now))
                    {
                        stream.CompleteHold();
                    }
                }
            }
        }

        /// <summary>
        /// Removes a stream, frees its set and completes a waiting stop (under the lock).
        /// </summary>
        private void Unregister(AdvertisingStream stream)
        {
            _streams.Remove(stream);
            if (stream.Slot != null)
            {
                stream.Slot.Owner = null;
                stream.Slot = null;
            }

            stream.Registered = false;
            stream.Stopping = false;
            stream.CompleteStop();
            stream.CompleteHold();
        }

        /// <summary>
        /// Time until the next round is needed (pure, under the lock). A completing operation wakes the pump itself.
        /// </summary>
        private TimeSpan NextDelay()
        {
            long now = Now();
            long next = long.MaxValue;

            // a free set and a stream without a set, or a set that is still missing: work for the next round
            bool streamWithoutSlot = _streams.Any(s => s.Slot == null && !s.Assigning);
            if (streamWithoutSlot && _slots.Any(s => s.Owner == null && !s.Busy))
            {
                next = now;
            }

            if (streamWithoutSlot && !_startInFlight && _slots.Count < Math.Min(_streams.Count, _options.MaxSets))
            {
                next = Math.Min(next, Math.Max(now, StartDue()));
            }

            // multiplexing: the next set whose dwell ends
            if (streamWithoutSlot)
            {
                HashSet<AdvertisingStream> pinned = SelectPinned(now);
                foreach (SlotState slotState in _slots.Where(s => s.Owner != null && !s.Busy && !pinned.Contains(s.Owner)))
                {
                    next = Math.Min(next, slotState.DwellEnd);
                }

                // a pin ends with the hot window of its stream
                foreach (AdvertisingStream stream in pinned.Where(s => _slots.Count < _streams.Count))
                {
                    next = Math.Min(next, stream.ChangedAt + Ticks(_options.HotWindow));
                }
            }

            // a wait for the data to stay on air ends when the data has been on its set long enough
            foreach (AdvertisingStream stream in _streams.Where(s => s.HasHold && s.Slot != null && s.HandedVersion == s.Version))
            {
                next = Math.Min(next, stream.HandedAt + stream.HoldTicks);
            }

            foreach (AdvertisingStream stream in _streams.Where(s => s.Stopping))
            {
                next = Math.Min(next, stream.StopDeadline);
                if (stream.HandedVersion == stream.Version && stream.SettledVersion == stream.Version)
                {
                    next = Math.Min(next, stream.HandedAt + Ticks(Dwell));
                }
            }

            return next == long.MaxValue ? Timeout.InfiniteTimeSpan : _time.GetElapsedTime(now, Math.Max(now, next));
        }

        // ------------------------------------------------------------------ diagnostics

        /// <inheritdoc />
        public AdvertisingShaperSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                long now = Now();
                HashSet<AdvertisingStream> pinned = SelectPinned(now);
                bool multiplexing = _streams.Count > _slots.Count && _slots.Count > 0;
                long timeouts = _timeoutsOfRemovedSlots + _slots.Sum(s => (long)s.Slot.CallbackTimeouts) - _timeoutBaseline;

                List<AdvertisingStreamInfo> streams = _streams.Select((stream, index) => new AdvertisingStreamInfo(
                    index,
                    stream.ManufacturerId,
                    Convert.ToHexString(stream.Data),
                    stream.Slot == null ? null : _slots.IndexOf(stream.Slot),
                    multiplexing && pinned.Contains(stream),
                    stream.HandedCount,
                    Milliseconds(stream.DelayMax),
                    stream.HandedCount == 0 ? 0 : Milliseconds(stream.DelaySum) / stream.HandedCount,
                    Milliseconds(stream.Slot == null ? Math.Max(stream.WithoutSlotMax, now - stream.WithoutSlotSince) : stream.WithoutSlotMax))).ToList();

                return new AdvertisingShaperSnapshot(
                    _streams.Count,
                    _slots.Count,
                    _limit == int.MaxValue ? null : _limit,
                    _startInFlight,
                    multiplexing ? "multiplexing" : "one set per stream",
                    _overloaded,
                    multiplexing ? pinned.Count : 0,
                    new AdvertisingShaperSettings(
                        _options.MaxSets,
                        (int)_options.Dwell.TotalMilliseconds,
                        (int)_options.RepeatBudget.TotalMilliseconds,
                        (int)_options.OverdueAfter.TotalMilliseconds,
                        (int)_options.HotWindow.TotalMilliseconds,
                        (int)_options.StartTimeout.TotalMilliseconds,
                        (int)_options.MinUpdateInterval.TotalMilliseconds,
                        _options.AdvertisingIntervalMs,
                        _options.AdvertisingType),
                    new AdvertisingShaperCounters(_setsStarted, _startFailures, _lastStartFailure, _lastStartFailureAt, _setsLost, _updatesDone, _updatesFailed, timeouts),
                    new AdvertisingShaperTimings(
                        _syncUpdate.ToRecord(), _syncStart.ToRecord(), _syncStop.ToRecord(), _round.ToRecord(), _timerLateness.ToRecord(), _heartbeatLateness.ToRecord(),
                        GC.CollectionCount(0) - _gcBase0, GC.CollectionCount(1) - _gcBase1, GC.CollectionCount(2) - _gcBase2,
                        (GC.GetTotalPauseDuration() - _gcPauseBase).TotalMilliseconds,
                        _slots.Select(s => s.Slot.CallbackInfo).ToList()),
                    streams);
            }
        }

        /// <inheritdoc />
        public void Apply(AdvertisingShaperChange change)
        {
            lock (_lock)
            {
                if (change.DwellMs is { } dwell)
                {
                    _options.Dwell = TimeSpan.FromMilliseconds(dwell);
                }

                if (change.MinUpdateIntervalMs is { } minUpdate)
                {
                    // read by the handlers on every round (IBluetoothLEAdvertiserDevice.MinUpdateInterval), so it takes effect at once
                    _options.MinUpdateInterval = TimeSpan.FromMilliseconds(minUpdate);
                }

                if (change.AdvertisingIntervalMs is { } advertisingInterval)
                {
                    // read when a set is created: applies to the next start or restart of a set
                    _options.AdvertisingIntervalMs = advertisingInterval;
                }

                if (change.AdvertisingType is { } advertisingType)
                {
                    _options.AdvertisingType = advertisingType;
                }

                if (change.RepeatBudgetMs is { } budget)
                {
                    _options.RepeatBudget = TimeSpan.FromMilliseconds(budget);
                }

                if (change.MaxSets is { } maxSets)
                {
                    bool raised = maxSets > _options.MaxSets;
                    _options.MaxSets = maxSets;
                    if (raised)
                    {
                        // growth is allowed again: forget the limit and the back-off and probe at once
                        _nextStart = _nextProbe = 0;
                        _probeDelay = _options.InitialProbeDelay;
                        _noSetDelay = _options.RestartDelay;
                        SetLimit(int.MaxValue);
                    }
                }

                if (change.ResetCounters)
                {
                    ResetCounters();
                }
            }

            Wake();
        }

        /// <inheritdoc />
        /// <remarks>
        /// Ownership: a set is claimed by marking it busy, exactly like a running operation, so the scheduling round neither
        /// hands data to it nor removes it as surplus while it is restarted. All claimed sets are stopped first and only then
        /// started again, one after the other, each with the newest data of its owner. A set that cannot be started is removed
        /// and its stream is queued again; the normal rounds then start a replacement. Every new platform set is booked in the
        /// state before it is started, so a dispose of the shaper during the restart cannot leak it.
        /// </remarks>
        public async Task<AdvertisingRestartResult> RestartSetsAsync(IReadOnlyList<int>? sets, CancellationToken cancellationToken = default)
        {
            List<int> requested;
            lock (_lock)
            {
                requested = sets?.ToList() ?? Enumerable.Range(0, _slots.Count).ToList();
            }

            Dictionary<int, AdvertisingRestartedSet> results = new();
            List<(int Number, SlotState State)> claimed = await ClaimSetsAsync(requested, results, cancellationToken).ConfigureAwait(false);

            // 1. stop every claimed set and wait for the stop callbacks: the stack may need zero active sets to recover
            bool[] stopConfirmed = await Task.WhenAll(claimed.Select(c => StopForRestartAsync(c.State))).ConfigureAwait(false);

            // 2. start them again, one after the other
            for (int i = 0; i < claimed.Count; i++)
            {
                results[claimed[i].Number] = await StartAgainAsync(claimed[i].Number, claimed[i].State, stopConfirmed[i]).ConfigureAwait(false);
            }

            Wake();
            return new AdvertisingRestartResult(requested.Select(n => results[n]).ToList());
        }

        /// <summary>
        /// Claims the sets for a restart by marking them busy. A set with an operation in flight is waited for (bounded);
        /// sets that do not exist or stay busy get their result entry at once.
        /// </summary>
        private async Task<List<(int Number, SlotState State)>> ClaimSetsAsync(List<int> requested, Dictionary<int, AdvertisingRestartedSet> results, CancellationToken cancellationToken)
        {
            List<(int Number, SlotState State)> claimed = new();
            List<int> open = requested.Distinct().ToList();
            long begin = Stopwatch.GetTimestamp();

            while (open.Count > 0)
            {
                lock (_lock)
                {
                    foreach (int number in open.ToList())
                    {
                        if (_disposed || number < 0 || number >= _slots.Count)
                        {
                            results[number] = new AdvertisingRestartedSet(number, false, false, _disposed ? "the shaper is disposed" : "no such set");
                            open.Remove(number);
                        }
                        else if (!_slots[number].Busy)
                        {
                            SlotState state = _slots[number];
                            state.Busy = true;
                            claimed.Add((number, state));
                            open.Remove(number);
                        }
                    }
                }

                if (open.Count == 0)
                {
                    break;
                }

                if (cancellationToken.IsCancellationRequested || Stopwatch.GetElapsedTime(begin) > _options.StartTimeout + _options.SlotOperationTimeout)
                {
                    foreach (int number in open)
                    {
                        results[number] = new AdvertisingRestartedSet(number, false, false, "an operation on the set did not finish in time");
                    }

                    break;
                }

                // a running operation completes on its own; real time on purpose (the operations run on the thread pool)
                await Task.Delay(5, CancellationToken.None).ConfigureAwait(false);
            }

            return claimed;
        }

        /// <summary>
        /// Stops the platform set of a claimed set.
        /// </summary>
        /// <returns>true if the stop callback was seen (the slot counts waits that ended without callback)</returns>
        private async Task<bool> StopForRestartAsync(SlotState state)
        {
            IAdvertisingSlot slot = state.Slot;
            int timeoutsBefore = slot.CallbackTimeouts;
            await TryAsync(async () =>
            {
                await slot.StopAsync().ConfigureAwait(false);
                return true;
            }, "stop").ConfigureAwait(false);

            return slot.CallbackTimeouts == timeoutsBefore;
        }

        /// <summary>
        /// Replaces the stopped platform set of a claimed set by a new one that starts with the newest data, and gives the set back.
        /// </summary>
        private async Task<AdvertisingRestartedSet> StartAgainAsync(int number, SlotState state, bool stopConfirmed)
        {
            IAdvertisingSlot oldSlot = state.Slot;
            IAdvertisingSlot? newSlot = null;
            string? note = null;
            try
            {
                newSlot = _offloadSlotCalls ? await Task.Run(_slotFactory).ConfigureAwait(false) : _slotFactory();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Advertising shaper: creating an advertising set for a restart failed");
            }

            (byte[] data, ushort manufacturerId, AdvertisingInterval interval, TxPowerLevel txPower, long version) values;
            bool proceed;
            lock (_lock)
            {
                proceed = newSlot != null && !_disposed && _slots.Contains(state);
                if (proceed)
                {
                    // book the new platform set before it is started: Dispose of the shaper then reaches it
                    state.Slot = newSlot!;
                    SubscribeLost(newSlot!, state);
                }

                values = state.StartValues();
            }

            // the old platform set was stopped; a shaper Dispose may have disposed it already (harmless)
            TryDispose(oldSlot);

            if (!proceed)
            {
                if (newSlot != null)
                {
                    TryDispose(newSlot);
                }

                lock (_lock)
                {
                    state.Busy = false;
                    note = _disposed ? "the shaper is disposed" : newSlot == null ? "no set could be created" : "the set was removed meanwhile";
                }

                return new AdvertisingRestartedSet(number, false, stopConfirmed, note);
            }

            IAdvertisingSlot startingSlot = newSlot!;
            bool started = await TryAsync(
                () => startingSlot.StartAsync(values.interval, values.txPower, values.manufacturerId, values.data),
                "start",
                _options.StartTimeout + _options.SlotOperationTimeout).ConfigureAwait(false);

            if (!started)
            {
                // also stops a start callback that arrives late
                await DiscardSlotAsync(startingSlot).ConfigureAwait(false);
                note = startingSlot.LastFailure ?? "no start callback in time";
            }

            lock (_lock)
            {
                state.Busy = false;
                if (_disposed)
                {
                    TryDispose(startingSlot);
                    return new AdvertisingRestartedSet(number, false, stopConfirmed, "the shaper is disposed");
                }

                if (started && _slots.Contains(state))
                {
                    BookRestartedSet(state, values.version);
                }
                else if (started)
                {
                    // removed meanwhile (lost): nobody owns this platform set any more
                    TryDispose(startingSlot);
                    note = "the set was removed meanwhile";
                    started = false;
                }
                else
                {
                    DropFailedRestart(state);
                }
            }

            return new AdvertisingRestartedSet(number, started, stopConfirmed, note);
        }

        /// <summary>
        /// A restarted set carries the data of <paramref name="version"/>; a newer value that arrived meanwhile is handed over by the
        /// next round (under the lock).
        /// </summary>
        private void BookRestartedSet(SlotState state, long version)
        {
            long now = Now();
            if (state.Owner is { } owner && version >= 0)
            {
                owner.HandedVersion = version;
                owner.HandedAt = now;
                owner.LastAirStart = now;
                if (owner.Version == version)
                {
                    owner.SettledVersion = version;
                }
            }

            state.DwellEnd = now + Ticks(Dwell);
        }

        /// <summary>
        /// A set that could not be started again is removed; its stream is queued again and the rounds start a replacement (under the lock).
        /// </summary>
        private void DropFailedRestart(SlotState state)
        {
            _startFailures++;
            _lastStartFailure = state.Slot.LastFailure ?? "restart: no start callback in time";
            _lastStartFailureAt = _time.GetUtcNow();
            Detach(state);
            _slots.Remove(state);
            _nextStart = Math.Max(_nextStart, Now() + Ticks(_options.RestartDelay));
            LogSetCount();
        }

        /// <summary>
        /// Sets all counters to zero (under the lock).
        /// </summary>
        private void ResetCounters()
        {
            _setsStarted = _startFailures = _setsLost = _updatesDone = _updatesFailed = 0;
            _lastStartFailure = null;
            _lastStartFailureAt = null;
            _timeoutsOfRemovedSlots = 0;
            _timeoutBaseline = _slots.Sum(s => (long)s.Slot.CallbackTimeouts);
            foreach (MaxTimer timer in new[] { _syncUpdate, _syncStart, _syncStop, _round, _timerLateness, _heartbeatLateness })
            {
                timer.Reset();
            }

            (_gcBase0, _gcBase1, _gcBase2, _gcPauseBase) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());
            foreach (AdvertisingStream stream in _streams)
            {
                stream.HandedCount = stream.DelaySum = stream.DelayMax = stream.WithoutSlotMax = 0;
                stream.WithoutSlotSince = Now();
            }
        }

        private double Milliseconds(long timestampUnits) => _time.GetElapsedTime(0, timestampUnits).TotalMilliseconds;

        /// <summary>
        /// number of streams that are started and not yet released (for the tests)
        /// </summary>
        internal int StreamCount()
        {
            lock (_lock)
            {
                return _streams.Count;
            }
        }

        /// <summary>
        /// true while a start or an operation on a set is running or planned (for the tests, to wait for the end of all work)
        /// </summary>
        internal bool HasWorkInFlight
        {
            get
            {
                lock (_lock)
                {
                    return _startInFlight || _slots.Any(s => s.Busy) || _streams.Any(s => s.Assigning);
                }
            }
        }

        /// <summary>
        /// Checks the bookkeeping for the tests: a stream owns at most one set and owner and set agree.
        /// </summary>
        /// <returns>a description of the first violation, null if the state is consistent</returns>
        internal string? FindInvariantViolation()
        {
            lock (_lock)
            {
                foreach (AdvertisingStream stream in _streams)
                {
                    if (_slots.Count(s => s.Owner == stream) > 1)
                    {
                        return "a stream owns more than one set";
                    }

                    if (stream.Slot != null && (stream.Slot.Owner != stream || !_slots.Contains(stream.Slot)))
                    {
                        return "stream.Slot does not match the owner of the set";
                    }
                }

                return _slots.Any(s => s.Owner != null && s.Owner.Slot != s) ? "the owner of a set does not point back to it" : null;
            }
        }

        // ------------------------------------------------------------------ time

        private long Now() => _time.GetTimestamp();

        /// <summary>
        /// The dwell that applies.
        /// </summary>
        private TimeSpan Dwell => _options.Dwell;

        /// <summary>
        /// Converts a timespan into timestamp units of the time provider.
        /// </summary>
        private long Ticks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        // ------------------------------------------------------------------ state classes

        /// <summary>
        /// Remembers the longest of many measured values and when it happened (under the lock of the shaper).
        /// </summary>
        private sealed class MaxTimer
        {
            private long _count;
            private double _maxMs;
            private DateTimeOffset? _at;

            /// <summary>Takes a value.</summary>
            public void Record(double milliseconds, DateTimeOffset at)
            {
                _count++;
                if (milliseconds > _maxMs)
                {
                    (_maxMs, _at) = (milliseconds, at);
                }
            }

            /// <summary>Forgets all values.</summary>
            public void Reset() => (_count, _maxMs, _at) = (0, 0, null);

            /// <summary>The state as a result record.</summary>
            public AdvertisingTimingMax ToRecord() => new(_count, _maxMs, _at);
        }

        /// <summary>
        /// A running set with its current owner. All fields are protected by the lock of the shaper.
        /// </summary>
        private sealed class SlotState(IAdvertisingSlot slot)
        {
            /// <summary>the platform set; replaced (under the lock) when the set is restarted</summary>
            public IAdvertisingSlot Slot { get; set; } = slot;

            // the last data and parameters handed to the set: a restart of a set without owner starts with them
            private byte[] _lastData = Array.Empty<byte>();
            private ushort _lastManufacturerId;
            private AdvertisingInterval _lastInterval;
            private TxPowerLevel _lastTxPower;

            /// <summary>Remembers what was handed to the set (under the lock).</summary>
            public void RememberStart(AdvertisingStream stream, Operation operation)
                => (_lastData, _lastManufacturerId, _lastInterval, _lastTxPower) = (operation.Data, operation.ManufacturerId, stream.Interval, stream.TxPower);

            /// <summary>
            /// The data and parameters a restart starts with: the newest of the owner, else what the set had last (under the lock).
            /// </summary>
            public (byte[] Data, ushort ManufacturerId, AdvertisingInterval Interval, TxPowerLevel TxPower, long Version) StartValues()
                => Owner is { } owner
                    ? (owner.Data, owner.ManufacturerId, owner.Interval, owner.TxPower, owner.Version)
                    : (_lastData, _lastManufacturerId, _lastInterval, _lastTxPower, -1);

            /// <summary>the stream whose data is on this set, null if the set is free</summary>
            public AdvertisingStream? Owner { get; set; }

            /// <summary>time before which the data of the owner is not replaced by another stream</summary>
            public long DwellEnd { get; set; }

            /// <summary>true while an operation on the set is in flight (never two at the same time)</summary>
            public bool Busy { get; set; }

            /// <summary>set by the Lost event of the slot (callback thread)</summary>
            public volatile bool Lost;
        }

        /// <summary>
        /// What a hand-over of data to a set means.
        /// </summary>
        [Flags]
        private enum OperationKind
        {
            /// <summary>the owner of the set gets new data, its dwell keeps running</summary>
            InPlace = 0,

            /// <summary>the stream was not the owner of the set before</summary>
            Takeover = 1,

            /// <summary>the dwell of the set starts again with this operation</summary>
            ResetDwell = 2,
        }

        /// <summary>
        /// One planned hand-over of data to a set (<paramref name="Version"/> is the version of the data at planning time).
        /// </summary>
        private sealed record Operation(SlotState Slot, AdvertisingStream Stream, long Version, byte[] Data, ushort ManufacturerId, long ChangedAt, OperationKind Kind);

        /// <summary>
        /// The advertiser of one device. Calls only change the state and wake the pump, they never wait for
        /// a set, except for the start of the first stream (bounded) and a stop (flush).
        /// </summary>
        private sealed class AdvertisingStream(AdvertisingShaper shaper) : IBluetoothLEAdvertiserDevice
        {
            // the fields below are protected by the lock of the shaper
            public byte[] Data = Array.Empty<byte>();
            public ushort ManufacturerId;
            public AdvertisingInterval Interval;
            public TxPowerLevel TxPower;
            public long Version;            // counts the changes of the data
            public long HandedVersion;      // version that was handed to a set (operation completed)
            public long SettledVersion;     // version that had a full dwell on a set (not a guarantee that an advertising event happened)
            public long ChangedAt;          // time of the last change
            public long HandedAt;           // time the current version was handed to a set
            public long LastAirStart;       // time the stream got on a set last
            public SlotState? Slot;
            public long CountedVersion;     // newest version whose first hand-over is in the delay statistics (not reset with the counters)
            public long HandedCount;        // changed values that were handed to a set
            public long DelaySum;           // sum of the delays between a change and its hand-over (timestamp units)
            public long DelayMax;
            public long WithoutSlotSince;   // time the stream lost its set (or was started)
            public long WithoutSlotMax;     // longest time without a set
            public bool Assigning;          // a takeover or start for this stream is in flight (it is not queued again)
            public bool Registered;         // started and not yet released
            public bool Stopping;
            public long StopDeadline;
            public bool Disposed;
            private TaskCompletionSource? _stopSignal;
            private TaskCompletionSource? _holdSignal;
            public long HoldTicks;          // time the data has to stay on air for the pending wait of KeepOnAirAsync

            /// <summary>true while a <see cref="KeepOnAirAsync"/> call waits</summary>
            public bool HasHold => _holdSignal != null;

            /// <summary>
            /// true if the current data is on a set and has been there for the requested time (under the lock)
            /// </summary>
            public bool HoldIsOver(long now) => Slot != null && HandedVersion == Version && now >= HandedAt + HoldTicks;

            /// <summary>
            /// true while the set of this stream must not be given to another stream (under the lock)
            /// </summary>
            public bool IsHolding(long now) => HasHold && HandedVersion == Version && now < HandedAt + HoldTicks;

            /// <inheritdoc />
            public TimeSpan MinUpdateInterval => shaper._options.MinUpdateInterval;

            /// <inheritdoc />
            public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
            {
                Task settled;
                bool first;
                lock (shaper._lock)
                {
                    if (Disposed || shaper._disposed)
                    {
                        return Task.CompletedTask;
                    }

                    Interval = advertisingIterval;
                    TxPower = txPowerLevel;
                    Stopping = false;
                    CompleteStop();
                    SetData(manufacturerId, rawData);

                    first = shaper._streams.Count == 0;
                    if (!Registered)
                    {
                        Registered = true;
                        LastAirStart = shaper.Now();
                        WithoutSlotSince = LastAirStart;
                        shaper._streams.Add(this);
                    }

                    settled = shaper._settled.Task;
                    shaper.EnsurePump();
                    shaper.Wake();
                }

                // the first stream waits (bounded) for the first start attempt, all others never wait
                return first ? shaper.WaitSettledAsync(settled) : Task.CompletedTask;
            }

            /// <inheritdoc />
            public Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
            {
                lock (shaper._lock)
                {
                    if (Registered && !Stopping && !Disposed && (ManufacturerId != manufacturerId || !Data.AsSpan().SequenceEqual(rawData)))
                    {
                        SetData(manufacturerId, rawData);
                        shaper.Wake();
                    }
                }

                return Task.CompletedTask;
            }

            /// <inheritdoc />
            public Task StopAdvertiseAsync()
            {
                lock (shaper._lock)
                {
                    if (!Registered || Stopping)
                    {
                        return _stopSignal?.Task ?? Task.CompletedTask;
                    }

                    // the last telegram has to stay on a set for a full dwell (the handler holds it longer before), the round releases the stream
                    Stopping = true;
                    StopDeadline = shaper.Now() + shaper.Ticks(shaper._options.StopFlushTimeout);
                    _stopSignal = NewSignal();
                    shaper.Wake();
                    return _stopSignal.Task;
                }
            }

            /// <inheritdoc />
            public bool TracksTimeOnAir => true;

            /// <inheritdoc />
            public Task KeepOnAirAsync(TimeSpan duration)
            {
                lock (shaper._lock)
                {
                    // nothing is on air for a stream that is not running; without any set it never will be
                    if (!Registered || Stopping || Disposed || (shaper._slots.Count == 0 && !shaper._startInFlight))
                    {
                        return Task.CompletedTask;
                    }

                    // the longest request wins, the round completes the wait and keeps the set from rotating meanwhile
                    HoldTicks = Math.Max(_holdSignal == null ? 0 : HoldTicks, shaper.Ticks(duration));
                    _holdSignal ??= NewSignal();
                    shaper.Wake();
                    return _holdSignal.Task;
                }
            }

            /// <inheritdoc />
            public void Dispose()
            {
                lock (shaper._lock)
                {
                    if (Disposed)
                    {
                        return;
                    }

                    Disposed = true;

                    // no flush: Dispose never waits
                    if (Registered)
                    {
                        shaper.Unregister(this);
                        shaper.Wake();
                    }
                }
            }

            /// <summary>
            /// Updates the diagnostics of the stream when data was handed to a set (under the lock of the shaper).
            /// </summary>
            public void RecordHandOver(Operation operation, long completedAt, TimeProvider time)
            {
                // only the first hand-over of a changed value is a delay of that change: the same data handed over again
                // (after a lost or failed set) has been on air before and is not measured from its old change time
                if (operation.Version > CountedVersion)
                {
                    CountedVersion = operation.Version;
                    long delay = Math.Max(completedAt - operation.ChangedAt, 0);
                    HandedCount++;
                    DelaySum += delay;
                    DelayMax = Math.Max(DelayMax, delay);
                }

                if (Slot == null)
                {
                    WithoutSlotMax = Math.Max(WithoutSlotMax, completedAt - WithoutSlotSince);
                }
            }

            /// <summary>
            /// Completes a waiting <see cref="KeepOnAirAsync"/> (under the lock of the shaper).
            /// </summary>
            public void CompleteHold()
            {
                _holdSignal?.TrySetResult();
                _holdSignal = null;
            }

            /// <summary>
            /// Completes a waiting <see cref="StopAdvertiseAsync"/> (under the lock of the shaper).
            /// </summary>
            public void CompleteStop()
            {
                _stopSignal?.TrySetResult();
                _stopSignal = null;
            }

            /// <summary>
            /// Stores new data as a change (under the lock of the shaper).
            /// </summary>
            private void SetData(ushort manufacturerId, byte[] rawData)
            {
                ManufacturerId = manufacturerId;
                Data = rawData.ToArray();
                Version++;
                ChangedAt = shaper.Now();
            }
        }
    }
}
