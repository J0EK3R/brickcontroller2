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
    /// Threading: the scheduling is <see cref="TickAsync"/>, one short round that only decides and never waits for a
    /// set. Slot operations (start, update) run on their own and publish their result when they complete: a slow or
    /// hanging set is only "busy" and never delays the other sets. A busy set never gets a second operation, the newest
    /// data is handed over when the operation is complete. At most one start is in flight. The pump task runs the rounds,
    /// the tests call them directly with a controllable <see cref="TimeProvider"/>. State is only changed under
    /// <see cref="_lock"/> (short, no awaits).
    /// </para>
    /// <para>
    /// Kinds: a telegram needs either a non-connectable or a connectable set (<see cref="AdvertisingKinds.Of"/>). The two kinds
    /// are scheduled as separate pools that share one set limit; a set never carries a telegram of the other kind. A kind that
    /// has streams but no set takes one set from the other kind (<see cref="RetireDonorForStarvedKind"/>).
    /// </para>
    /// <para>
    /// Safety invariant: no set keeps an old telegram on air. A set whose start or update failed is stopped and
    /// disposed (a start callback that arrives late is stopped by the slot itself) and the stream is queued again.
    /// A set that has no owner any more is given to another stream or stopped.
    /// </para>
    /// </summary>
    public sealed class AdvertisingShaper : IDisposable, IAdvertisingShaperDiagnostics
    {
        private readonly Func<AdvertisingKind, IAdvertisingSlot?> _slotFactory;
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
        private bool _startAfterRetire;             // the next start follows a retired set, so a failure may only mean that the platform is slow
        private int _retiring;                      // sets taken from one kind for the other that are not stopped yet (no start meanwhile)
        private IAdvertisingSlot? _pendingStartSlot; // the set that is being started, so Dispose can stop it
        private int _limit = int.MaxValue;          // number of sets that could be started at most (unknown = max)
        private long _nextStart;                    // earliest time for the next start of a set (short delays after a lost or failed set)
        private long _nextProbe;                    // earliest time for the next start ABOVE the known limit (back-off of the probes)
        private TimeSpan _probeDelay;               // current back-off of the probe attempts (at least one set runs)
        private TimeSpan _noSetDelay;               // current retry delay while no set runs at all
        private int _setCount = -1;                 // number of running sets at the last log message
        private bool _multiplexing;                 // true while there are more streams than sets
        private bool _overloaded;                   // true while even fair rotation exceeds the repeat budget

        /// <summary>
        /// Creates the shaper.
        /// </summary>
        /// <param name="slotFactory">creates a new, not yet started set of the given kind; null if the platform cannot create one</param>
        /// <param name="options">tunable values</param>
        /// <param name="logger">logger; only changes (set limit, mode, overload) are logged, never single telegrams</param>
        /// <param name="timeProvider">time source, the system time if null</param>
        /// <param name="runPump">false in tests that drive <see cref="TickAsync"/> themselves</param>
        /// <param name="offloadSlotCalls">true (production): every call of a slot starts on a thread-pool thread, because its synchronous part
        /// (a binder call on Android) can block and must never hold up the scheduling round of the other sets;
        /// false in tests that need the fake sets to complete inside the round</param>
        public AdvertisingShaper(Func<AdvertisingKind, IAdvertisingSlot?> slotFactory, AdvertisingShaperOptions options, ILogger logger, TimeProvider? timeProvider = null, bool runPump = true, bool offloadSlotCalls = true)
        {
            _slotFactory = slotFactory;
            _options = options;
            _logger = logger;
            _time = timeProvider ?? TimeProvider.System;
            _runPump = runPump;
            _offloadSlotCalls = offloadSlotCalls;
            _probeDelay = options.InitialProbeDelay;
            _noSetDelay = options.RestartDelay;
        }

        /// <summary>
        /// Creates a stream, the advertiser of one device (handler). It does nothing until it is started.
        /// </summary>
        public IBluetoothLEAdvertiserDevice CreateStream() => new AdvertisingStream(this);

        /// <inheritdoc />
        public AdvertisingShaperStatus GetStatus()
        {
            lock (_lock)
            {
                return new AdvertisingShaperStatus(
                    _streams.Count,
                    _slots.Count(s => s.Kind == AdvertisingKind.NonConnectable),
                    _slots.Count(s => s.Kind == AdvertisingKind.Connectable),
                    _limit == int.MaxValue ? null : _limit,
                    _multiplexing,
                    _overloaded,
                    _options.MaxSets,
                    (int)_options.Dwell.TotalMilliseconds);
            }
        }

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
            try
            {
                RemoveLostAndSurplusSlots();
                RetireDonorForStarvedKind();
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
                    _logger.LogWarning("Advertising shaper: an advertising set was lost");
                }

                // per kind: a connectable set is stopped when the last connectable stream is gone (no stale telegram on air)
                foreach (AdvertisingKind kind in AdvertisingKinds.All)
                {
                    int wanted = WantedSets(kind);
                    foreach (SlotState slotState in SlotsOf(kind).Where(s => s.Owner == null && !s.Busy).ToList())
                    {
                        if (SlotsOf(kind).Count <= wanted)
                        {
                            break;
                        }

                        _slots.Remove(slotState);
                        removed.Add(slotState);
                    }
                }

                LogSetCount();
            }

            foreach (SlotState slotState in removed)
            {
                _ = DiscardSlotAsync(slotState.Slot);
            }
        }

        /// <summary>
        /// The streams of one kind (under the lock).
        /// </summary>
        private List<AdvertisingStream> StreamsOf(AdvertisingKind kind) => _streams.Where(s => s.Kind == kind).ToList();

        /// <summary>
        /// The sets of one kind (under the lock).
        /// </summary>
        private List<SlotState> SlotsOf(AdvertisingKind kind) => _slots.Where(s => s.Kind == kind).ToList();

        /// <summary>
        /// Number of sets one kind should have at most: one per stream, limited by the maximum (under the lock).
        /// </summary>
        private int WantedSets(AdvertisingKind kind) => Math.Min(StreamsOf(kind).Count, _options.MaxSets);

        /// <summary>
        /// true if a stream waits for a set of this kind that is not on air yet (nothing is on its way) and the platform
        /// cannot give another set: the kind has no set at all, sets exist only for the other kind and the total set limit is
        /// reached (a start would be a probe or is not allowed). It then needs a set taken from the other kind (under the lock).
        /// </summary>
        private bool IsStarved(AdvertisingKind kind)
            => _slots.Count > 0 && (IsProbe() || _slots.Count >= _options.MaxSets)
                && SlotsOf(kind).Count == 0 && _streams.Any(s => s.Kind == kind && s.Slot == null && !s.Assigning);

        /// <summary>
        /// true if the stream can wait for nothing: no set of its kind runs, none is being started and none is being
        /// taken from the other kind (under the lock). Waiting operations of the stream (hold, stop) end then at once.
        /// </summary>
        private bool HasNoSetToWaitFor(AdvertisingStream stream)
            => !_slots.Any(s => s.Kind == stream.Kind) && !_startInFlight && _retiring == 0 && !IsWaitingWithStopTelegram(stream);

        /// <summary>
        /// true if the stream is stopping, its last telegram (the stop telegram, often the zero) has not been on a set yet and the other
        /// kind exists, so the set of its kind may have been taken away by a retire: it keeps waiting (bounded by the stop
        /// deadline) and is served first, so the stop telegram is not lost (under the lock).
        /// </summary>
        private bool IsWaitingWithStopTelegram(AdvertisingStream stream)
            => stream.Stopping && !stream.HasAiredLastTelegram && _streams.Any(s => s.Kind != stream.Kind);

        /// <summary>
        /// Looks for the set of the other kind that a starved kind can take over.
        /// The donor is not busy, its owner is neither holding, stopping (last telegram not yet aired) nor one of the hot (pinned)
        /// streams and its dwell is over; free
        /// sets first. The other kind keeps one set, except when the starved streams are overdue: then the two kinds
        /// alternate on a single set (under the lock).
        /// </summary>
        /// <param name="starved">the kind that needs a set</param>
        /// <param name="now">current time</param>
        /// <param name="eligibleAt">time the best candidate can be taken, long.MaxValue if there is none (a busy set wakes the pump)</param>
        /// <returns>the set that can be taken now, null if there is none yet</returns>
        private SlotState? FindDonor(AdvertisingKind starved, long now, out long eligibleAt)
        {
            AdvertisingKind other = starved == AdvertisingKind.Connectable ? AdvertisingKind.NonConnectable : AdvertisingKind.Connectable;
            List<SlotState> candidates = SlotsOf(other);
            eligibleAt = long.MaxValue;
            if (candidates.Count == 0)
            {
                return null;
            }

            // the last set of the other kind is only taken when a starved stream has been waiting for too long
            long earliest = 0;
            if (candidates.Count == 1)
            {
                // a stop telegram does not wait for the overdue time
                earliest = StreamsOf(starved).Where(s => s.Slot == null).Min(s => IsWaitingWithStopTelegram(s) ? 0 : s.LastAirStart + Ticks(_options.OverdueAfter) + 1);
            }

            HashSet<AdvertisingStream> pinned = SelectPinned(other, now);
            bool multiplexing = StreamsOf(other).Count > candidates.Count;
            SlotState? best = null;
            foreach (SlotState slotState in candidates.Where(s => !s.Busy))
            {
                AdvertisingStream? owner = slotState.Owner;
                if (owner != null && multiplexing && pinned.Contains(owner))
                {
                    continue;
                }

                // a stopping stream keeps its set until its last telegram had its time on air (the round then releases the
                // stream and the set is free); a stop telegram that is not on the set yet is waited for as well
                if (owner != null && owner.Stopping && !owner.HasAiredLastTelegram)
                {
                    continue;
                }

                long ownerEnd = owner == null ? 0 : Math.Max(slotState.DwellEnd, Math.Max(owner.HoldEnd, owner.Stopping ? owner.HandedAt + Ticks(Dwell) : 0));
                long at = owner == null ? earliest : Math.Max(earliest, ownerEnd);
                if (at < eligibleAt)
                {
                    (eligibleAt, best) = (at, slotState);
                }
            }

            return best != null && eligibleAt <= now ? best : null;
        }

        /// <summary>
        /// If a kind is starved (<see cref="IsStarved"/>), takes one set from the other kind: the set is removed, its owner
        /// queues again and the set is stopped in the background. No start begins before it is stopped (the platform must have
        /// released it, otherwise the start would fail and lower the limit). The starved kind then starts an ordinary set.
        /// </summary>
        private void RetireDonorForStarvedKind()
        {
            SlotState? donor = null;
            lock (_lock)
            {
                if (_startInFlight || _retiring > 0 || _disposed)
                {
                    return;
                }

                long now = Now();
                foreach (AdvertisingKind kind in AdvertisingKinds.All.Where(IsStarved))
                {
                    donor = FindDonor(kind, now, out _);
                    if (donor != null)
                    {
                        if (SlotsOf(donor.Kind).Count == 1)
                        {
                            _logger.LogWarning("Advertising shaper: connectable and non-connectable telegrams share a single advertising set");
                        }

                        // a hold that is over is complete: the owner loses its set before the round completes the holds
                        if (donor.Owner != null && donor.Owner.HoldIsOver(now))
                        {
                            donor.Owner.CompleteHold();
                        }

                        Detach(donor);
                        _slots.Remove(donor);
                        _retiring++;
                        _startAfterRetire = true;
                        LogSetCount();
                        break;
                    }
                }
            }

            if (donor != null)
            {
                _ = RetireAsync(donor.Slot);
            }
        }

        /// <summary>
        /// Stops a set that was taken from its kind and lets the shaper start again (in the background).
        /// </summary>
        private async Task RetireAsync(IAdvertisingSlot slot)
        {
            await DiscardSlotAsync(slot).ConfigureAwait(false);
            lock (_lock)
            {
                _retiring--;
            }

            Wake();
        }

        /// <summary>
        /// Begins to start one more set if there is a stream without a set and no free set for it, the limit allows it, the
        /// probe delay has passed and no other start is in flight. The start runs on its own, so it never holds up the
        /// other sets.
        /// </summary>
        private void BeginStartIfNeeded()
        {
            AdvertisingStream stream;
            AdvertisingKind kind;
            long version;
            byte[] data;
            ushort manufacturerId;
            bool probe;
            int runningSets;
            lock (_lock)
            {
                long now = Now();
                AdvertisingStream? candidate = null;
                AdvertisingKind candidateKind = AdvertisingKind.NonConnectable;
                if (!_startInFlight && !_disposed && _retiring == 0 && _slots.Count < _options.MaxSets && now >= StartDue())
                {
                    // the kind with the fewest sets first, so a kind without a set is served before the other one grows; with equal
                    // numbers the kind whose waiting stream has been off air longest (the kind a set was just taken for)
                    foreach (AdvertisingKind k in AdvertisingKinds.All.OrderBy(k => SlotsOf(k).Count).ThenBy(k => OldestWaiting(k)))
                    {
                        candidate = FindStartCandidate(k, now);
                        if (candidate != null)
                        {
                            candidateKind = k;
                            break;
                        }
                    }
                }

                if (candidate == null)
                {
                    return;
                }

                stream = candidate;
                kind = candidateKind;

                // While the set limit is known the start is a probe that is likely to fail, perhaps slowly. The stream it
                // is made for stays in the rotation meanwhile (it is not "assigning"), otherwise it would be silent for
                // the whole answer time, which is dangerous when it is the only stream that waits for a set.
                probe = IsProbe();
                runningSets = _slots.Count;
                stream.Assigning = !probe;
                (version, data, manufacturerId) = (stream.Version, stream.Data, stream.ManufacturerId);
                _startInFlight = true;
            }

            _ = StartSlotAsync(stream, kind, version, data, manufacturerId, probe, runningSets);
        }

        /// <summary>
        /// Time the longest waiting stream of one kind got on air last, long.MaxValue if no stream waits (under the lock).
        /// </summary>
        private long OldestWaiting(AdvertisingKind kind)
            => StreamsOf(kind).Where(s => s.Slot == null && !s.Assigning).Select(s => IsWaitingWithStopTelegram(s) ? long.MinValue : s.LastAirStart).DefaultIfEmpty(long.MaxValue).Min();

        /// <summary>
        /// Finds the stream of one kind a new set should be started for: there are fewer sets of the kind than it wants, and the
        /// stream has neither a set nor a free set of its kind to take. A kind without any set that is above the known limit is
        /// served by <see cref="RetireDonorForStarvedKind"/> as soon as the other kind can give a set up (that comes first in the
        /// round); only if it cannot yet, the start is a probe that follows the probe back-off (under the lock).
        /// </summary>
        /// <returns>the stream, null if no start is needed for this kind</returns>
        private AdvertisingStream? FindStartCandidate(AdvertisingKind kind, long now)
        {
            if (SlotsOf(kind).Count >= WantedSets(kind))
            {
                return null;
            }

            int freeSlots = SlotsOf(kind).Count(s => s.Owner == null && !s.Busy);
            return OrderCandidates(StreamsOf(kind).Where(s => s.Slot == null && !s.Assigning), SelectPinned(kind, now), now).Skip(freeSlots).FirstOrDefault();
        }

        /// <summary>
        /// Starts a new set with the data of a stream. A failed start with no running set is retried after a short delay
        /// (nothing to protect, the limit is not worth learning); a failed start with running sets is the discovery of the
        /// set limit and backs off.
        /// </summary>
        private async Task StartSlotAsync(AdvertisingStream stream, AdvertisingKind kind, long version, byte[] data, ushort manufacturerId, bool probe, int runningSets)
        {
            IAdvertisingSlot? slot = null;
            bool started = false;
            try
            {
                // creating the slot may already talk to the platform: off the scheduling round
                slot = _offloadSlotCalls ? await Task.Run(() => _slotFactory(kind)).ConfigureAwait(false) : _slotFactory(kind);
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
                        AddStartedSlot(slot!, kind, stream, version, data, manufacturerId);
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
                    OnStartFailed(probe, runningSets);
                }
            }

            SignalSettled();
            Wake();
        }

        /// <summary>
        /// Books a started set and gives it to the stream it was started for (under the lock).
        /// </summary>
        private void AddStartedSlot(IAdvertisingSlot slot, AdvertisingKind kind, AdvertisingStream stream, long version, byte[] data, ushort manufacturerId)
        {
            SlotState slotState = new(slot, kind);
            slot.Lost += _ =>
            {
                slotState.Lost = true;
                Wake();
            };

            _probeDelay = _options.InitialProbeDelay;
            _noSetDelay = _options.RestartDelay;
            _startAfterRetire = false;
            if (_slots.Count + 1 > _limit)
            {
                SetLimit(int.MaxValue); // more sets than assumed: the limit is not known any more
            }

            // initial stagger: the dwell ends of the sets are spread evenly over one dwell, so a waiting stream
            // never has to wait for all sets at once
            int index = SlotsOf(kind).Count;
            int wanted = WantedSets(kind);
            _slots.Add(slotState);
            LogSetCount();
            Publish(new Operation(slotState, stream, version, data, manufacturerId, OperationKind.Takeover | OperationKind.ResetDwell), true, Now());
            if (slotState.Owner != null)
            {
                slotState.DwellEnd += Ticks(Dwell) * index / Math.Max(wanted, 1);
            }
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
            // the start after a retired set may fail only because the platform has not released the set yet: that says
            // nothing about the limit, so it is tried again after the restart delay (once, then the failure counts)
            if (_startAfterRetire)
            {
                _startAfterRetire = false;
                _nextStart = Math.Max(_nextStart, Now() + Ticks(_options.RestartDelay));
                return;
            }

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
        private async Task<bool> TryAsync(Func<Task<bool>> operation, string name, TimeSpan? timeout = null)
        {
            try
            {
                // the synchronous part of the call runs on a pool thread, so a blocking call holds up nothing but its own set
                Task<bool> call = _offloadSlotCalls ? Task.Run(operation) : operation();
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
                LogMode();

                // the two kinds are planned separately: a set is only ever handed data of its own kind
                bool overloaded = false;
                foreach (AdvertisingKind kind in AdvertisingKinds.All)
                {
                    HashSet<AdvertisingStream> pinned = SelectPinned(kind, now);
                    overloaded |= IsOverloaded(kind, pinned, now);
                    PlanKind(kind, pinned, now, operations);
                }

                SetOverloaded(overloaded);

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
        /// Plans the operations for the streams and sets of one kind (under the lock).
        /// </summary>
        private void PlanKind(AdvertisingKind kind, HashSet<AdvertisingStream> pinned, long now, List<Operation> operations)
        {
            foreach (AdvertisingStream stream in StreamsOf(kind).Where(s => s.Slot != null && !s.Slot.Busy && pinned.Contains(s) && s.HandedVersion != s.Version))
            {
                operations.Add(new Operation(stream.Slot!, stream, stream.Version, stream.Data, stream.ManufacturerId, OperationKind.ResetDwell));
            }

            Queue<AdvertisingStream> queue = new(OrderCandidates(StreamsOf(kind).Where(s => s.Slot == null && !s.Assigning), pinned, now));
            IEnumerable<SlotState> rotatingSlots = SlotsOf(kind)
                .Where(s => !s.Busy && (s.Owner == null || !pinned.Contains(s.Owner)))
                .OrderBy(s => s.Owner == null ? long.MinValue : s.DwellEnd);

            foreach (SlotState slotState in rotatingSlots)
            {
                AdvertisingStream? owner = slotState.Owner;
                if ((owner == null || (now >= slotState.DwellEnd && !owner.IsHolding(now))) && queue.Count > 0)
                {
                    AdvertisingStream next = queue.Dequeue();
                    operations.Add(new Operation(slotState, next, next.Version, next.Data, next.ManufacturerId, OperationKind.Takeover | OperationKind.ResetDwell));
                }
                else if (owner != null && owner.HandedVersion != owner.Version)
                {
                    operations.Add(new Operation(slotState, owner, owner.Version, owner.Data, owner.ManufacturerId, OperationKind.InPlace));
                }
            }
        }

        /// <summary>
        /// Selects the streams of one kind that keep a set of their own (pure, under the lock).
        /// With not more streams than sets of the kind that is every stream. Otherwise it is the k most recently changed streams
        /// (hot streams, changed within the hot window), with the largest k for which the remaining streams still meet the
        /// repeat budget on the remaining sets: ceil((N-k)/(S-k)) dwells. At least one set always rotates.
        /// </summary>
        private HashSet<AdvertisingStream> SelectPinned(AdvertisingKind kind, long now)
        {
            List<AdvertisingStream> kindStreams = StreamsOf(kind);
            int streams = kindStreams.Count;
            int slots = SlotsOf(kind).Count;
            if (streams <= slots)
            {
                return new HashSet<AdvertisingStream>(kindStreams);
            }

            if (slots == 0)
            {
                return new HashSet<AdvertisingStream>();
            }

            // hot streams, most recently changed first
            long hotWindow = Ticks(_options.HotWindow);
            List<AdvertisingStream> hot = kindStreams.Where(s => now - s.ChangedAt < hotWindow).OrderByDescending(s => s.ChangedAt).ToList();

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
        /// true if even the fair rotation (no pins) of one kind over its final number of sets exceeds the repeat budget (pure).
        /// The number of sets is final when the growth is not pending.
        /// </summary>
        private bool IsOverloaded(AdvertisingKind kind, HashSet<AdvertisingStream> pinned, long now)
        {
            int streams = StreamsOf(kind).Count;
            int slots = SlotsOf(kind).Count;
            // final: all wanted sets run, a probe is not due yet, or the limit of the platform is known (a probe may then fail again)
            bool final = slots >= WantedSets(kind) || now < StartDue() || _limit != int.MaxValue;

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
                slotState.Owner = null;
            }

            if (!stream.Registered || stream.Kind != slotState.Kind)
            {
                // the stream went away or needs the other kind of set meanwhile: nobody owns the data on the set, the
                // next round frees or reuses it (for a stream of its own kind)
                slotState.Owner = null;
                return;
            }

            if (stream.Slot != null && stream.Slot != slotState)
            {
                // never leave a second set owned by the stream: the old set is freed and given away or stopped
                stream.Slot.Owner = null;
            }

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
                foreach (AdvertisingStream stream in _streams.Where(s => s.Stopping).ToList())
                {
                    bool aired = stream.HasAiredLastTelegram && now >= stream.HandedAt + Ticks(Dwell);
                    if (aired || HasNoSetToWaitFor(stream) || now >= stream.StopDeadline)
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
                foreach (AdvertisingStream stream in _streams.Where(s => s.HasHold))
                {
                    if (HasNoSetToWaitFor(stream) || stream.HoldIsOver(now))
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

            foreach (AdvertisingKind kind in AdvertisingKinds.All)
            {
                next = Math.Min(next, NextDelayOfKind(kind, now));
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

        /// <summary>
        /// Time of the next round that the streams and sets of one kind need (pure, under the lock).
        /// </summary>
        private long NextDelayOfKind(AdvertisingKind kind, long now)
        {
            long next = long.MaxValue;
            List<SlotState> kindSlots = SlotsOf(kind);

            // a free set and a stream without a set, or a set that is still missing: work for the next round
            bool streamWithoutSlot = StreamsOf(kind).Any(s => s.Slot == null && !s.Assigning);
            if (streamWithoutSlot && kindSlots.Any(s => s.Owner == null && !s.Busy))
            {
                next = now;
            }

            if (streamWithoutSlot && !_startInFlight && _retiring == 0 && kindSlots.Count < WantedSets(kind))
            {
                if (IsStarved(kind))
                {
                    // a set of the other kind may become available for this kind (a retire wakes the pump)
                    next = Math.Min(next, FindDonor(kind, now, out long eligibleAt) != null ? now : eligibleAt);
                }

                if (_slots.Count < _options.MaxSets)
                {
                    next = Math.Min(next, Math.Max(now, StartDue()));
                }
            }

            // multiplexing: the next set whose dwell ends
            if (streamWithoutSlot)
            {
                HashSet<AdvertisingStream> pinned = SelectPinned(kind, now);
                foreach (SlotState slotState in kindSlots.Where(s => s.Owner != null && !s.Busy && !pinned.Contains(s.Owner)))
                {
                    next = Math.Min(next, slotState.DwellEnd);
                }

                // a pin ends with the hot window of its stream
                foreach (AdvertisingStream stream in pinned.Where(s => kindSlots.Count < StreamsOf(kind).Count))
                {
                    next = Math.Min(next, stream.ChangedAt + Ticks(_options.HotWindow));
                }
            }

            return next;
        }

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
                    return _startInFlight || _retiring > 0 || _slots.Any(s => s.Busy) || _streams.Any(s => s.Assigning);
                }
            }
        }

        /// <summary>
        /// Checks the bookkeeping for the tests: a stream owns at most one set, owner and set agree and the kinds match.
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

                if (_slots.Any(s => s.Owner != null && s.Owner.Kind != s.Kind))
                {
                    return "a set is owned by a stream that needs the other kind of set";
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
        /// A running set with its current owner. All fields are protected by the lock of the shaper.
        /// </summary>
        private sealed class SlotState(IAdvertisingSlot slot, AdvertisingKind kind)
        {
            public IAdvertisingSlot Slot { get; } = slot;

            /// <summary>kind of the set, fixed for its whole life; only streams of this kind own it</summary>
            public AdvertisingKind Kind { get; } = kind;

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
        private sealed record Operation(SlotState Slot, AdvertisingStream Stream, long Version, byte[] Data, ushort ManufacturerId, OperationKind Kind);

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
            public AdvertisingKind Kind;    // kind of set the current data needs
            public bool Assigning;          // a takeover or start for this stream is in flight (it is not queued again)
            public bool Registered;         // started and not yet released
            public bool Stopping;
            public long StopDeadline;
            public bool Disposed;
            private TaskCompletionSource? _stopSignal;
            private TaskCompletionSource? _holdSignal;
            public long HoldTicks;          // time the data has to stay on air for the pending wait of KeepOnAirAsync

            /// <summary>true if the current data is on a set and had a full dwell there (the time check is up to the caller; under the lock)</summary>
            public bool HasAiredLastTelegram => HandedVersion == Version && SettledVersion == Version;

            /// <summary>true while a <see cref="KeepOnAirAsync"/> call waits</summary>
            public bool HasHold => _holdSignal != null;

            /// <summary>
            /// true if the current data is on a set and has been there for the requested time (under the lock)
            /// </summary>
            public bool HoldIsOver(long now) => Slot != null && HandedVersion == Version && now >= HandedAt + HoldTicks;

            /// <summary>
            /// time until which the set of this stream must not be given away because of a pending wait for the data to stay on
            /// air, 0 if there is none (under the lock)
            /// </summary>
            public long HoldEnd => HasHold && HandedVersion == Version ? HandedAt + HoldTicks : 0;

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
                    if (!Registered || Stopping || Disposed || shaper.HasNoSetToWaitFor(this))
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

                // the new telegram needs the other kind of set: the stream leaves its set (it stays on air for the
                // streams of its kind, or is stopped as surplus) and queues for a set of the new kind
                Kind = AdvertisingKinds.Of(manufacturerId, Data);
                if (Slot != null && Slot.Kind != Kind)
                {
                    Slot.Owner = null;
                    Slot = null;
                    HandedVersion = SettledVersion = -1;
                }
            }
        }
    }
}
