using System;
using System.Collections.Generic;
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
    /// Threading: one pump task is the only caller of the slot operations, so no slot sees two concurrent calls.
    /// The streams only change their state under <see cref="_lock"/> (short, no awaits) and wake the pump.
    /// The scheduling itself is <see cref="TickAsync"/>: one round that is driven by the pump in production and
    /// directly by the tests, with a controllable <see cref="TimeProvider"/>.
    /// </para>
    /// <para>
    /// Safety invariant: no set keeps an old telegram on air. A set whose start or update failed is stopped and
    /// disposed (a start callback that arrives late is stopped by the slot itself) and the stream is queued again.
    /// A set that has no owner any more is given to another stream or stopped in the same round.
    /// </para>
    /// </summary>
    public sealed class AdvertisingShaper : IDisposable
    {
        private readonly Func<IAdvertisingSlot?> _slotFactory;
        private readonly AdvertisingShaperOptions _options;
        private readonly TimeProvider _time;
        private readonly ILogger _logger;
        private readonly bool _runPump;

        /// <summary>
        /// protects all fields below and the state of the streams and slots
        /// </summary>
        private readonly object _lock = new();

        /// <summary>
        /// streams that are started (and not yet released after a stop)
        /// </summary>
        private readonly List<AdvertisingStream> _streams = new();

        /// <summary>
        /// the running sets; only <see cref="TickAsync"/> adds or removes entries
        /// </summary>
        private readonly List<SlotState> _slots = new();

        /// <summary>
        /// makes sure that only one scheduling round runs at a time
        /// </summary>
        private readonly SemaphoreSlim _tickGate = new(1, 1);

        /// <summary>
        /// wakes the pump (a stream changed, a set was lost, ...); counts at most one
        /// </summary>
        private readonly SemaphoreSlim _wake = new(0, 1);

        private CancellationTokenSource _pumpCancellation = new();
        private Task _pumpTask = Task.CompletedTask;
        private bool _pumpRunning;
        private bool _disposed;

        /// <summary>
        /// completed by the end of the next scheduling round, awaited by the start of the first stream
        /// </summary>
        private TaskCompletionSource _roundDone = NewSignal();

        private int _limit = int.MaxValue;          // number of sets that could be started at most (unknown = max)
        private long _nextProbe;                    // earliest time for the next attempt to start a set
        private TimeSpan _probeDelay;               // current back-off of the probe attempts
        private int _setCount = -1;                 // number of running sets at the last log message
        private bool _multiplexing;                 // true while there are more streams than sets
        private bool _overloaded;                   // true while even fair rotation exceeds the repeat budget

        /// <summary>
        /// Creates the shaper.
        /// </summary>
        /// <param name="slotFactory">creates a new, not yet started set; null if the platform cannot create one</param>
        /// <param name="options">tunable values</param>
        /// <param name="logger">logger; only changes (set limit, mode, overload) are logged, never single telegrams</param>
        /// <param name="timeProvider">time source, the system time if null</param>
        /// <param name="runPump">false in tests that drive <see cref="TickAsync"/> themselves</param>
        public AdvertisingShaper(Func<IAdvertisingSlot?> slotFactory, AdvertisingShaperOptions options, ILogger logger, TimeProvider? timeProvider = null, bool runPump = true)
        {
            _slotFactory = slotFactory;
            _options = options;
            _logger = logger;
            _time = timeProvider ?? TimeProvider.System;
            _runPump = runPump;
            _probeDelay = options.InitialProbeDelay;
        }

        /// <summary>
        /// Creates a stream, the advertiser of one device (handler). It does nothing until it is started.
        /// </summary>
        public IBluetoothLEAdvertiserDevice CreateStream() => new AdvertisingStream(this);

        /// <summary>
        /// Stops all sets and ends the pump. Never blocks. Safe to call several times.
        /// </summary>
        public void Dispose()
        {
            List<SlotState> slots;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                slots = _slots.ToList();
                _slots.Clear();
                foreach (AdvertisingStream stream in _streams)
                {
                    stream.Slot = null;
                    stream.CompleteStop();
                }

                _streams.Clear();
                _roundDone.TrySetResult();
            }

            _pumpCancellation.Cancel();

            // disposing a slot stops its set without waiting
            foreach (SlotState slotState in slots)
            {
                TryDispose(slotState.Slot);
            }
        }

        /// <summary>
        /// One scheduling round: drops lost and surplus sets, starts missing sets, hands data to the sets,
        /// releases streams that finished stopping.
        /// </summary>
        /// <returns>the time until the next round is needed (infinite if only a change can make one necessary)</returns>
        public async Task<TimeSpan> TickAsync()
        {
            await _tickGate.WaitAsync().ConfigureAwait(false);
            try
            {
                TaskCompletionSource roundDone;
                lock (_lock)
                {
                    roundDone = _roundDone;
                    _roundDone = NewSignal();
                }

                await RemoveLostAndSurplusSlotsAsync().ConfigureAwait(false);
                await StartMissingSlotAsync().ConfigureAwait(false);
                await ExecuteAsync(PlanOperations()).ConfigureAwait(false);
                ReleaseStoppedStreams();
                await RemoveLostAndSurplusSlotsAsync().ConfigureAwait(false);

                roundDone.TrySetResult();

                lock (_lock)
                {
                    return NextDelay();
                }
            }
            finally
            {
                _tickGate.Release();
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
                    if (_streams.Count == 0 && _slots.Count == 0)
                    {
                        _pumpRunning = false;
                        return;
                    }
                }

                try
                {
                    await _wake.WaitAsync(delay, token).ConfigureAwait(false);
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

        // ------------------------------------------------------------------ sets

        /// <summary>
        /// Removes sets that were lost and sets that are not needed (more sets than streams) and stops them.
        /// Only free sets are surplus, so no stream loses its set.
        /// </summary>
        private async Task RemoveLostAndSurplusSlotsAsync()
        {
            List<SlotState> removed = new();
            lock (_lock)
            {
                foreach (SlotState slotState in _slots.Where(s => s.Lost).ToList())
                {
                    Detach(slotState);
                    _slots.Remove(slotState);
                    removed.Add(slotState);
                    _nextProbe = Math.Max(_nextProbe, Now() + Ticks(_options.RestartDelay));
                    _logger.LogWarning("Advertising shaper: an advertising set was lost");
                }

                int wanted = Math.Min(_streams.Count, _options.MaxSets);
                foreach (SlotState slotState in _slots.Where(s => s.Owner == null).ToList())
                {
                    if (_slots.Count <= wanted)
                    {
                        break;
                    }

                    _slots.Remove(slotState);
                    removed.Add(slotState);
                }

                LogSetCount();
            }

            foreach (SlotState slotState in removed)
            {
                await DiscardSlotAsync(slotState.Slot).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Starts one more set if there is a stream without a set and no free set for it, the limit allows it and the
        /// probe delay has passed. A failed start is the discovery of the set limit.
        /// </summary>
        private async Task StartMissingSlotAsync()
        {
            AdvertisingStream? stream;
            long now;
            lock (_lock)
            {
                now = Now();
                int wanted = Math.Min(_streams.Count, _options.MaxSets);
                int freeSlots = _slots.Count(s => s.Owner == null);
                stream = _slots.Count < wanted && now >= _nextProbe && !_disposed
                    ? OrderCandidates(_streams.Where(s => s.Slot == null), SelectPinned(now), now).Skip(freeSlots).FirstOrDefault()
                    : null;
                if (stream == null)
                {
                    return;
                }
            }

            long version;
            byte[] data;
            ushort manufacturerId;
            lock (_lock)
            {
                (version, data, manufacturerId) = (stream.Version, stream.Data, stream.ManufacturerId);
            }

            IAdvertisingSlot? slot = _slotFactory();
            bool started = slot != null && await TryAsync(() => slot.StartAsync(stream.Interval, stream.TxPower, manufacturerId, data), "start").ConfigureAwait(false);

            if (!started)
            {
                if (slot != null)
                {
                    // also stops a start callback that arrives late
                    await DiscardSlotAsync(slot).ConfigureAwait(false);
                }

                lock (_lock)
                {
                    SetLimit(_slots.Count);
                    _nextProbe = Now() + Ticks(_probeDelay);
                    _probeDelay = TimeSpan.FromTicks(Math.Min(_probeDelay.Ticks * 2, _options.MaxProbeDelay.Ticks));
                }

                return;
            }

            lock (_lock)
            {
                SlotState slotState = new(slot!);
                slot!.Lost += _ =>
                {
                    slotState.Lost = true;
                    Wake();
                };

                if (_disposed)
                {
                    // the shaper was disposed while the set was starting
                    TryDispose(slot);
                    return;
                }

                _probeDelay = _options.InitialProbeDelay;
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
                Publish(new Operation(slotState, stream, version, data, manufacturerId, true, true), true, Now());
                if (slotState.Owner != null)
                {
                    slotState.DwellEnd += Ticks(_options.Dwell) * index / Math.Max(wanted, 1);
                }
            }
        }

        /// <summary>
        /// Stops a set that is not wanted any more and disposes it. Never throws.
        /// </summary>
        private async Task DiscardSlotAsync(IAdvertisingSlot slot)
        {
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
        /// Runs a slot operation with a timeout and turns every failure into false.
        /// </summary>
        private async Task<bool> TryAsync(Func<Task<bool>> operation, string name)
        {
            try
            {
                return await operation().WaitAsync(_options.SlotOperationTimeout, _time).ConfigureAwait(false);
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
        private static void Detach(SlotState slotState)
        {
            AdvertisingStream? owner = slotState.Owner;
            slotState.Owner = null;
            if (owner != null)
            {
                owner.Slot = null;
                owner.HandedVersion = owner.SettledVersion = -1;
            }
        }

        // ------------------------------------------------------------------ planning

        /// <summary>
        /// Decides which data goes to which set in this round (pure, under the lock).
        /// <list type="number">
        /// <item>Pinned streams keep their set; a changed one is replaced in place at once.</item>
        /// <item>All other sets rotate over the remaining streams. A set whose dwell has elapsed (or that is free)
        /// takes the head of the queue (<see cref="OrderCandidates"/>).</item>
        /// <item>The data of a stream that sits on a set whose dwell has not elapsed yet is replaced in place, but the
        /// dwell is not restarted, so a changing stream cannot keep a set to itself.</item>
        /// </list>
        /// </summary>
        private List<Operation> PlanOperations()
        {
            List<Operation> operations = new();
            lock (_lock)
            {
                long now = Now();
                HashSet<AdvertisingStream> pinned = SelectPinned(now);
                LogMode();

                foreach (AdvertisingStream stream in _streams.Where(s => s.Slot != null && pinned.Contains(s) && s.HandedVersion != s.Version))
                {
                    operations.Add(new Operation(stream.Slot!, stream, stream.Version, stream.Data, stream.ManufacturerId, false, true));
                }

                Queue<AdvertisingStream> queue = new(OrderCandidates(_streams.Where(s => s.Slot == null), pinned, now));
                IEnumerable<SlotState> rotatingSlots = _slots
                    .Where(s => s.Owner == null || !pinned.Contains(s.Owner))
                    .OrderBy(s => s.Owner == null ? long.MinValue : s.DwellEnd);

                foreach (SlotState slotState in rotatingSlots)
                {
                    AdvertisingStream? owner = slotState.Owner;
                    if ((owner == null || now >= slotState.DwellEnd) && queue.Count > 0)
                    {
                        AdvertisingStream next = queue.Dequeue();
                        operations.Add(new Operation(slotState, next, next.Version, next.Data, next.ManufacturerId, true, true));
                    }
                    else if (owner != null && owner.HandedVersion != owner.Version)
                    {
                        operations.Add(new Operation(slotState, owner, owner.Version, owner.Data, owner.ManufacturerId, false, false));
                    }
                }
            }

            return operations;
        }

        /// <summary>
        /// Selects the streams that keep a set of their own (under the lock).
        /// With not more streams than sets that is every stream. Otherwise it is the k most recently changed streams
        /// (hot streams, changed within the hot window), with the largest k for which the remaining streams still meet the
        /// repeat budget on the remaining sets: ceil((N-k)/(S-k)) dwells. At least one set always rotates.
        /// If even k = 0 exceeds the budget the shaper is overloaded: it logs once and keeps the fair rotation.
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
                    SetOverloaded(false);
                    return new HashSet<AdvertisingStream>(hot.Take(pins));
                }
            }

            // the overload can only be judged when the number of sets is final (the growth is not pending)
            if (slots >= Math.Min(streams, _options.MaxSets) || now < _nextProbe)
            {
                SetOverloaded(!MeetsBudget(streams, slots));
            }

            return new HashSet<AdvertisingStream>();
        }

        /// <summary>
        /// true if rotating the streams over the sets repeats every stream within the repeat budget.
        /// </summary>
        private bool MeetsBudget(int streams, int sets)
            => (streams + sets - 1) / sets * _options.Dwell <= _options.RepeatBudget;

        /// <summary>
        /// Logs when the shaper enters or leaves the overload state (fair rotation exceeds the repeat budget).
        /// </summary>
        private void SetOverloaded(bool overloaded)
        {
            if (overloaded != _overloaded)
            {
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
        /// Runs the planned operations on all sets in parallel and publishes the results.
        /// </summary>
        private async Task ExecuteAsync(List<Operation> operations)
        {
            await Task.WhenAll(operations.Select(RunOperationAsync)).ConfigureAwait(false);
        }

        /// <summary>
        /// Hands the data to one set. A set whose update failed is stopped and dropped: it must not keep an old telegram
        /// on air.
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
                Publish(operation, success, completedAt);
            }
        }

        /// <summary>
        /// Books the result of an operation (under the lock).
        /// </summary>
        private void Publish(Operation operation, bool success, long completedAt)
        {
            SlotState slotState = operation.Slot;
            AdvertisingStream stream = operation.Stream;

            if (!success)
            {
                Detach(slotState);
                _slots.Remove(slotState);
                stream.HandedVersion = stream.SettledVersion = -1;
                _nextProbe = Math.Max(_nextProbe, completedAt + Ticks(_options.RestartDelay));
                LogSetCount();
                return;
            }

            if (operation.Takeover && slotState.Owner != null)
            {
                // the previous owner had its dwell on the set; its data stays valid and it queues for its next turn
                slotState.Owner.Slot = null;
                slotState.Owner = null;
            }

            if (!stream.Registered)
            {
                // the stream went away meanwhile: nobody owns the data on the set, the next part of the round frees or reuses it
                slotState.Owner = null;
                return;
            }

            slotState.Owner = stream;
            stream.Slot = slotState;
            stream.HandedVersion = operation.Version;
            stream.HandedAt = completedAt;
            stream.LastAirStart = completedAt;

            if (operation.ResetDwell)
            {
                slotState.DwellEnd = completedAt + Ticks(_options.Dwell);
                stream.SettledVersion = operation.Version;
            }
            else if (completedAt + Ticks(_options.Dwell) <= slotState.DwellEnd)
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
                foreach (AdvertisingStream stream in _streams.Where(s => s.Stopping).ToList())
                {
                    bool aired = stream.HandedVersion == stream.Version && stream.SettledVersion == stream.Version
                        && now >= stream.HandedAt + Ticks(_options.Dwell);
                    if (aired || _slots.Count == 0 || now >= stream.StopDeadline)
                    {
                        Unregister(stream);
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
        }

        /// <summary>
        /// Time until the next round is needed (under the lock).
        /// </summary>
        private TimeSpan NextDelay()
        {
            long now = Now();
            long next = long.MaxValue;

            // a free set and a stream without a set, or a set that is still missing: work for the next round
            bool streamWithoutSlot = _streams.Any(s => s.Slot == null);
            if (streamWithoutSlot && _slots.Any(s => s.Owner == null))
            {
                next = now;
            }

            if (streamWithoutSlot && _slots.Count < Math.Min(_streams.Count, _options.MaxSets))
            {
                next = Math.Min(next, Math.Max(now, _nextProbe));
            }

            // multiplexing: the next set whose dwell ends
            if (streamWithoutSlot)
            {
                HashSet<AdvertisingStream> pinned = SelectPinned(now);
                foreach (SlotState slotState in _slots.Where(s => s.Owner != null && !pinned.Contains(s.Owner)))
                {
                    next = Math.Min(next, slotState.DwellEnd);
                }

                // a pin ends with the hot window of its stream
                foreach (AdvertisingStream stream in pinned.Where(s => _slots.Count < _streams.Count))
                {
                    next = Math.Min(next, stream.ChangedAt + Ticks(_options.HotWindow));
                }
            }

            foreach (AdvertisingStream stream in _streams.Where(s => s.Stopping))
            {
                next = Math.Min(next, stream.StopDeadline);
                if (stream.HandedVersion == stream.Version && stream.SettledVersion == stream.Version)
                {
                    next = Math.Min(next, stream.HandedAt + Ticks(_options.Dwell));
                }
            }

            return next == long.MaxValue ? Timeout.InfiniteTimeSpan : _time.GetElapsedTime(now, Math.Max(now, next));
        }

        // ------------------------------------------------------------------ time

        private long Now() => _time.GetTimestamp();

        /// <summary>
        /// Converts a timespan into timestamp units of the time provider.
        /// </summary>
        private long Ticks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        // ------------------------------------------------------------------ state classes

        /// <summary>
        /// A running set with its current owner. All fields are protected by the lock of the shaper.
        /// </summary>
        private sealed class SlotState(IAdvertisingSlot slot)
        {
            public IAdvertisingSlot Slot { get; } = slot;

            /// <summary>the stream whose data is on this set, null if the set is free</summary>
            public AdvertisingStream? Owner { get; set; }

            /// <summary>time before which the data of the owner is not replaced by another stream</summary>
            public long DwellEnd { get; set; }

            /// <summary>set by the Lost event of the slot (callback thread)</summary>
            public volatile bool Lost;
        }

        /// <summary>
        /// One planned hand-over of data to a set.
        /// </summary>
        /// <param name="Slot">the set</param>
        /// <param name="Stream">the stream whose data is handed over</param>
        /// <param name="Version">version of the data at planning time</param>
        /// <param name="Data">the data</param>
        /// <param name="ManufacturerId">manufacturer id of the data</param>
        /// <param name="Takeover">true if the stream was not the owner of the set before</param>
        /// <param name="ResetDwell">true if the dwell of the set starts again with this operation</param>
        private sealed record Operation(SlotState Slot, AdvertisingStream Stream, long Version, byte[] Data, ushort ManufacturerId, bool Takeover, bool ResetDwell);

        /// <summary>
        /// The advertiser of one device. Calls only change the state and wake the pump, they never wait for
        /// a set, except for the start of the first stream (one scheduling round) and a stop (flush).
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
            public long SettledVersion;     // version that is guaranteed to have had a full dwell on a set
            public long ChangedAt;          // time of the last change
            public long HandedAt;           // time the current version was handed to a set
            public long LastAirStart;       // time the stream got on a set last
            public SlotState? Slot;
            public bool Registered;         // started and not yet released
            public bool Stopping;
            public long StopDeadline;
            public bool Disposed;
            private TaskCompletionSource? _stopSignal;

            /// <inheritdoc />
            public TimeSpan MinUpdateInterval => shaper._options.MinUpdateInterval;

            /// <inheritdoc />
            public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
            {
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

                    bool first = shaper._streams.Count == 0;
                    if (!Registered)
                    {
                        Registered = true;
                        LastAirStart = shaper.Now();
                        shaper._streams.Add(this);
                    }

                    shaper.EnsurePump();
                    shaper.Wake();

                    // the first stream waits for one round (one start attempt), all others never wait
                    return first ? shaper._roundDone.Task : Task.CompletedTask;
                }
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

                    // the last telegram has to stay on a set for a full dwell, the round releases the stream
                    Stopping = true;
                    StopDeadline = shaper.Now() + shaper.Ticks(shaper._options.StopFlushTimeout);
                    _stopSignal = NewSignal();
                    shaper.Wake();
                    return _stopSignal.Task;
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
