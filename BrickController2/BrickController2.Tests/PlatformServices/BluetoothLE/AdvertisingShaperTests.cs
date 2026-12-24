using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// Tests of the <see cref="AdvertisingShaper"/>. The scheduling rounds are driven by the tests
/// (<see cref="AdvertisingShaper.TickAsync"/>) with a manual clock, so there are no sleeps and no timers.
/// </summary>
public class AdvertisingShaperTests
{
    private const ushort ManufacturerId = 0xFFF0;

    /// <summary>
    /// Logger that only remembers the warnings.
    /// </summary>
    private sealed class WarningCollector(List<string> warnings) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                warnings.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>
    /// Shaper with fake sets. The fake platform offers at most <see cref="Limit"/> running sets.
    /// </summary>
    private sealed class Harness : IDisposable
    {
        public ManualTimeProvider Time { get; } = new();
        public SynchronizedList<FakeAdvertisingSlot> Slots { get; } = new();
        public int Limit { get; set; } = int.MaxValue;

        /// <summary>time in ms the fake platform needs to release a stopped set; until then it still counts for the limit</summary>
        public int ReleaseDelayMs { get; set; }
        public int FactoryCalls { get; private set; }

        /// <summary>called for every new set before it is handed to the shaper (to install gates)</summary>
        public Action<FakeAdvertisingSlot>? OnCreate { get; set; }
        public AdvertisingShaper Shaper { get; }

        /// <summary>every payload that was handed to a set: time in ms since the start, set number, id (first byte), revision (second byte)</summary>
        public List<(int Time, int Slot, byte Id, byte Revision)> Aired { get; } = new();

        private readonly long _start;
        private readonly List<int> _recorded = new();

        /// <summary>warnings written by the shaper</summary>
        public List<string> Warnings { get; } = new();

        public Harness(AdvertisingShaperOptions? options = null, bool runPump = false, bool offloadSlotCalls = false)
        {
            Shaper = new AdvertisingShaper(CreateSlot, options ?? new AdvertisingShaperOptions(), new WarningCollector(Warnings), Time, runPump, offloadSlotCalls);
            _start = Time.GetTimestamp();
        }

        /// <summary>milliseconds since the start of the test</summary>
        public int Elapsed => (int)Time.GetElapsedTime(_start).TotalMilliseconds;

        /// <summary>Records the payloads that were handed to the sets since the last call.</summary>
        private void Record()
        {
            for (int i = 0; i < Slots.Count; i++)
            {
                if (_recorded.Count <= i)
                {
                    _recorded.Add(0);
                }

                // a snapshot: the sets append to their call list from pool threads
                FakeAdvertisingSlot.Call[] calls = Slots[i].Calls.ToArray();
                foreach (FakeAdvertisingSlot.Call call in calls.Skip(_recorded[i]))
                {
                    // a start that failed never got the payload on air
                    if (call.Data != null && Slots[i].StartSucceeds)
                    {
                        Aired.Add((Elapsed, i, call.Data[0], call.Data.Length > 1 ? call.Data[1] : (byte)0));
                    }
                }

                _recorded[i] = calls.Length;
            }
        }

        /// <summary>Lets the time pass in small steps and runs the rounds, like the pump would.</summary>
        public async Task RunAsync(int milliseconds, int step = 10)
        {
            for (int elapsed = 0; elapsed < milliseconds; elapsed += step)
            {
                Time.AdvanceMs(step);
                await SettleAsync();
            }
        }

        /// <summary>Longest time between two airings of a stream (or until the end) in a time window.</summary>
        public int MaxGap(byte id, int from, int to)
        {
            List<int> times = Aired.Where(a => a.Id == id && a.Time >= from && a.Time <= to).Select(a => a.Time).Prepend(from).Append(to).ToList();
            return times.Zip(times.Skip(1), (a, b) => b - a).Max();
        }

        private IAdvertisingSlot CreateSlot()
        {
            FactoryCalls++;
            FakeAdvertisingSlot slot = new() { Clock = () => Elapsed };
            slot.StartSucceeds = Slots.Count(s => s.IsActive || (s.StoppedAtMs >= 0 && Elapsed < s.StoppedAtMs + ReleaseDelayMs)) < Limit;
            OnCreate?.Invoke(slot);
            Slots.Add(slot);
            return slot;
        }

        /// <summary>highest number of operations that ran on one set at the same time</summary>
        public int MaxOperationsPerSet => Slots.Count == 0 ? 0 : Slots.Max(s => s.MaxConcurrentOperations);

        /// <summary>sets that are running now</summary>
        public List<FakeAdvertisingSlot> Active => Slots.Where(s => s.IsActive).ToList();

        /// <summary>payloads that are on air now</summary>
        public List<byte> OnAir => Active.Select(s => s.OnAir![0]).OrderBy(b => b).ToList();

        /// <summary>Runs rounds until no immediate follow-up is needed; returns the last delay.</summary>
        public async Task<TimeSpan> SettleAsync()
        {
            TimeSpan delay;
            int rounds = 0;
            do
            {
                delay = await Shaper.TickAsync();
            }
            while (delay == TimeSpan.Zero && ++rounds < 50);

            Record();
            return delay;
        }

        /// <summary>
        /// Waits (real time, bounded) until no start or operation of the shaper is running any more. The operations finish on
        /// pool threads, so a round alone does not tell that the state has settled.
        /// </summary>
        public async Task WaitUntilIdleAsync()
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (Shaper.HasWorkInFlight)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the shaper must finish all running operations");
                await Task.Yield();
            }
        }

        /// <summary>Starts a stream (payload is one byte) and runs the rounds.</summary>
        public async Task<IBluetoothLEAdvertiserDevice> StartStreamAsync(byte value, byte revision = 0)
        {
            IBluetoothLEAdvertiserDevice stream = Shaper.CreateStream();
            Task start = stream.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, revision == 0 ? [value] : [value, revision]);
            await SettleAsync();
            await start;
            return stream;
        }

        public void Dispose() => Shaper.Dispose();
    }

    /// <summary>options without pins (nothing is ever hot), to test the pure rotation</summary>
    private static AdvertisingShaperOptions NoPins => new() { HotWindow = TimeSpan.Zero };

    private static Task Update(IBluetoothLEAdvertiserDevice stream, byte value)
        => stream.UpdateAdvertisedDataAsync(ManufacturerId, [value]);

    private static Task Update(IBluetoothLEAdvertiserDevice stream, byte id, byte revision)
        => stream.UpdateAdvertisedDataAsync(ManufacturerId, [id, revision]);

    /// <summary>Starts streams 1..count (payload id, revision 1) on a platform with the given number of sets.</summary>
    private static async Task<(Harness Harness, List<IBluetoothLEAdvertiserDevice> Streams)> MultiplexAsync(int streams, int sets, AdvertisingShaperOptions? options = null)
    {
        Harness h = new(options) { Limit = sets };
        List<IBluetoothLEAdvertiserDevice> list = new();
        for (byte id = 1; id <= streams; id++)
        {
            list.Add(await h.StartStreamAsync(id, 1));
        }

        return (h, list);
    }

    [Fact]
    public async Task EveryStreamGetsItsOwnSetWhileThereAreEnoughSets()
    {
        using Harness h = new();

        await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        await h.StartStreamAsync(3);

        h.Active.Should().HaveCount(3);
        h.OnAir.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task ChangedDataIsReplacedInPlaceOnTheOwnSetOnly()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        FakeAdvertisingSlot slotOfA = h.Slots.Single(s => s.OnAir![0] == 1);
        FakeAdvertisingSlot slotOfB = h.Slots.Single(s => s.OnAir![0] == 2);

        await Update(a, 10);
        await h.SettleAsync();

        slotOfA.OnAir.Should().Equal(10);
        slotOfA.Calls.Select(c => c.Operation).Should().Equal("start", "update");
        slotOfB.Calls.Select(c => c.Operation).Should().Equal("start");
    }

    [Fact]
    public async Task EqualDataIsNotSentAgain()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);

        await Update(a, 1);
        await h.SettleAsync();

        h.Slots.Single().Calls.Should().HaveCount(1);
    }

    [Fact]
    public async Task UpdateAndRoundNeverWaitForAHangingSet()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        TaskCompletionSource gate = new();
        h.Slots.Single().UpdateGate = gate.Task;
        await Update(a, 2);
        Task<TimeSpan> round = h.Shaper.TickAsync(); // the set hangs inside the update, the round does not

        Task update = Update(a, 3);

        round.IsCompleted.Should().BeTrue();
        update.IsCompleted.Should().BeTrue();

        // the newest value is handed over as soon as the hanging operation is complete
        gate.SetResult();
        await h.SettleAsync();
        h.Slots.Single().OnAir.Should().Equal(3);
    }

    [Fact]
    public async Task HangingUpdateOfOneSetDoesNotDelayAnotherSet()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        IBluetoothLEAdvertiserDevice b = await h.StartStreamAsync(2);
        FakeAdvertisingSlot slotOfA = h.Slots.Single(s => s.OnAir![0] == 1);
        FakeAdvertisingSlot slotOfB = h.Slots.Single(s => s.OnAir![0] == 2);
        TaskCompletionSource gate = new();
        slotOfA.UpdateGate = gate.Task;

        await Update(a, 10);
        await h.SettleAsync();
        await Update(b, 20);
        await h.SettleAsync();

        slotOfB.OnAir.Should().Equal(20);
        slotOfA.OnAir.Should().Equal([(byte)1], "the update of set A is still in flight");
        gate.SetResult();
    }

    [Fact]
    public async Task PendingStartDoesNotDelayChangesOnRunningSets()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        TaskCompletionSource gate = new();
        h.OnCreate = slot => slot.StartGate = gate.Task;
        Task startB = h.Shaper.CreateStream().StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [2]);
        await h.SettleAsync(); // the second set is starting and hangs

        await Update(a, 10);
        await h.SettleAsync();

        h.Slots[0].OnAir.Should().Equal(10);
        gate.SetResult();
        await h.SettleAsync();
        h.OnAir.Should().Equal(2, 10);
    }

    [Fact]
    public async Task SlowStartIsUsedAndNotDiscarded()
    {
        using Harness h = new();
        TaskCompletionSource gate = new();
        h.OnCreate = slot => slot.StartGate = gate.Task;
        IBluetoothLEAdvertiserDevice a = h.Shaper.CreateStream();
        Task start = a.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [1]);
        await h.SettleAsync();

        h.Time.AdvanceMs(300); // the callback is slow, but far below the start timeout
        await h.SettleAsync();
        gate.SetResult();
        await h.SettleAsync();
        await start;

        h.OnAir.Should().Equal(1);
        h.FactoryCalls.Should().Be(1);
        h.Slots.Single().Disposed.Should().BeFalse();
    }

    [Fact]
    public async Task StartOfTheFirstStreamDoesNotWaitForASlowStart()
    {
        using Harness h = new();
        h.OnCreate = slot => slot.StartGate = new TaskCompletionSource().Task; // never completes
        IBluetoothLEAdvertiserDevice a = h.Shaper.CreateStream();
        Task start = a.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [1]);
        await h.SettleAsync();

        await start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // returns after the attempt wait (100 ms)

        start.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task FailedFirstStartIsRetriedQuicklyWhileNoSetRuns()
    {
        using Harness h = new() { Limit = 0 };
        await h.StartStreamAsync(1);
        h.Active.Should().BeEmpty();
        h.Limit = int.MaxValue;

        h.Time.AdvanceMs(199);
        await h.SettleAsync();
        h.Active.Should().BeEmpty();

        h.Time.AdvanceMs(1);
        await h.SettleAsync();
        h.OnAir.Should().Equal(1);
    }

    [Fact]
    public async Task StreamDisposedDuringAStartLeavesNoActiveSet()
    {
        using Harness h = new();
        TaskCompletionSource gate = new();
        h.OnCreate = slot => slot.StartGate = gate.Task;
        IBluetoothLEAdvertiserDevice a = h.Shaper.CreateStream();
        _ = a.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [1]);
        await h.SettleAsync();

        a.Dispose();
        gate.SetResult();
        await h.SettleAsync();

        h.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task StopDuringAStartLeavesNoActiveSet()
    {
        using Harness h = new();
        TaskCompletionSource gate = new();
        h.OnCreate = slot => slot.StartGate = gate.Task;
        IBluetoothLEAdvertiserDevice a = h.Shaper.CreateStream();
        _ = a.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [1]);
        await h.SettleAsync();
        Task stop = a.StopAdvertiseAsync();
        await h.SettleAsync();
        stop.IsCompleted.Should().BeFalse("a set is still starting, the bytes may get on air");

        gate.SetResult();
        h.Time.AdvanceMs(200);
        await h.SettleAsync();

        stop.IsCompleted.Should().BeTrue();
        h.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task ShaperDisposedDuringAStartLeavesNoActiveSet()
    {
        Harness h = new();
        TaskCompletionSource gate = new();
        h.OnCreate = slot => slot.StartGate = gate.Task;
        _ = h.Shaper.CreateStream().StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [1]);
        await h.SettleAsync();

        h.Dispose();
        gate.SetResult();
        await h.SettleAsync();

        h.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task SetLimitIsFoundAndProbedWithBackOff()
    {
        using Harness h = new() { Limit = 1 };
        await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        h.Active.Should().HaveCount(1);
        int calls = h.FactoryCalls;

        h.Time.AdvanceMs(4900);
        await h.SettleAsync();
        h.FactoryCalls.Should().Be(calls, "the next probe is not due yet");

        h.Time.AdvanceMs(200);
        await h.SettleAsync();
        h.FactoryCalls.Should().Be(calls + 1);

        // the back-off doubled: 10 s are needed now
        h.Time.AdvanceMs(9000);
        await h.SettleAsync();
        h.FactoryCalls.Should().Be(calls + 1);

        // the failed sets were stopped and disposed
        h.Slots.Where(s => !s.IsActive).Should().OnlyContain(s => s.Disposed && s.Calls.Any(c => c.Operation == "stop"));
    }

    [Fact]
    public async Task FreedSetIsFoundAgainByProbing()
    {
        using Harness h = new() { Limit = 1 };
        await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        h.Limit = 2; // another app released a set

        h.Time.AdvanceMs(5100);
        await h.SettleAsync();

        h.OnAir.Should().Equal(1, 2);
    }

    [Fact]
    public async Task LostSetIsCreatedAgainWithTheNewestData()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        h.Slots.Single().RaiseLost();
        await Update(a, 7);

        await h.SettleAsync();
        h.Active.Should().BeEmpty("the restart delay has not passed");

        h.Time.AdvanceMs(300);
        await h.SettleAsync();

        h.OnAir.Should().Equal(7);
    }

    [Fact]
    public async Task FailedUpdateStopsTheSetAndTheStreamGetsANewOne()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        FakeAdvertisingSlot first = h.Slots.Single();
        first.UpdateSucceeds = false;

        await Update(a, 2);
        await h.SettleAsync();

        first.Disposed.Should().BeTrue();
        first.OnAir.Should().BeNull("a set without the newest data must not stay on air");
        first.Calls.Select(c => c.Operation).Should().Contain("stop");

        h.Time.AdvanceMs(300);
        await h.SettleAsync();
        h.OnAir.Should().Equal(2);
    }

    [Fact]
    public async Task ZeroSetsAreHarmless()
    {
        using Harness h = new() { Limit = 0 };

        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await Update(a, 2);
        Task stop = a.StopAdvertiseAsync();
        await h.SettleAsync();

        stop.IsCompleted.Should().BeTrue("with no set there is nothing to wait for");
        h.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task StopKeepsTheLastBytesOnAirForAFullDwell()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        await Update(a, 0);
        Task stop = a.StopAdvertiseAsync();

        await h.SettleAsync();
        stop.IsCompleted.Should().BeFalse();
        h.OnAir.Should().Equal(0, 2);

        h.Time.AdvanceMs(119);
        await h.SettleAsync();
        stop.IsCompleted.Should().BeFalse();

        h.Time.AdvanceMs(1);
        await h.SettleAsync();
        stop.IsCompleted.Should().BeTrue();
        h.OnAir.Should().Equal([(byte)2], "the set of the stopped stream is stopped, nothing old stays on air");
    }

    [Fact]
    public async Task StopDoesNotWaitAgainWhenTheBytesHadTheirDwell()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await Update(a, 0);
        await h.SettleAsync();
        h.Time.AdvanceMs(130); // the caller already held the telegram

        Task stop = a.StopAdvertiseAsync();
        await h.SettleAsync();

        stop.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task StopIsBoundedInTime()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        TaskCompletionSource gate = new();
        h.Slots.Single().UpdateGate = gate.Task; // the set hangs, the bytes never get on air
        await Update(a, 0);
        Task round = h.Shaper.TickAsync();
        Task stop = a.StopAdvertiseAsync();

        h.Time.AdvanceMs(600);
        gate.SetResult();
        await round;
        await h.SettleAsync();

        stop.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task LastStreamStoppingStopsAllSetsEvenIfOneThrows()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        IBluetoothLEAdvertiserDevice b = await h.StartStreamAsync(2);
        h.Slots[0].StopThrows = true;

        Task stopA = a.StopAdvertiseAsync();
        Task stopB = b.StopAdvertiseAsync();
        h.Time.AdvanceMs(200);
        await h.SettleAsync();

        stopA.IsCompleted.Should().BeTrue();
        stopB.IsCompleted.Should().BeTrue();
        h.Slots.Should().OnlyContain(s => s.Disposed && !s.IsActive);
    }

    [Fact]
    public async Task DisposeWithoutStopDoesNotBlockAndFreesTheSet()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);

        a.Dispose();
        a.Dispose();
        await h.SettleAsync();

        h.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateAfterStopIsIgnoredAndAStreamCanBeStartedAgain()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        Task stop = a.StopAdvertiseAsync();
        h.Time.AdvanceMs(200);
        await h.SettleAsync();
        await stop;

        await Update(a, 9);
        await h.SettleAsync();
        h.Active.Should().BeEmpty();

        Task start = a.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [5]);
        await h.SettleAsync();
        await start;
        h.OnAir.Should().Equal(5);
    }

    [Fact]
    public async Task SurplusSetsAreStoppedWhenStreamsLeave()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);

        a.Dispose();
        await h.SettleAsync();

        h.OnAir.Should().Equal(2);
    }

    [Fact]
    public async Task PumpRunsAndRestartsAfterTheLastStreamLeft()
    {
        AdvertisingShaperOptions options = new() { Dwell = TimeSpan.FromMilliseconds(10) };
        FakeAdvertisingSlot? slot = null;
        TaskCompletionSource<bool> changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using AdvertisingShaper shaper = new(() =>
        {
            slot = new FakeAdvertisingSlot();
            slot.Changed += () => changed.TrySetResult(true);
            return slot;
        }, options, NullLogger.Instance);

        for (byte round = 1; round <= 2; round++)
        {
            IBluetoothLEAdvertiserDevice stream = shaper.CreateStream();
            await stream.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [round]).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            slot!.OnAir.Should().Equal(round);

            await stream.UpdateAdvertisedDataAsync(ManufacturerId, [(byte)(round + 10)]);
            await stream.StopAdvertiseAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            slot.Calls.Select(c => c.Operation).Should().Contain("update");
            stream.Dispose();
        }
    }

    // ------------------------------------------------------------------ multiplexing

    [Fact]
    public async Task WithMoreStreamsThanSetsEveryStreamIsOnAirWithinOneCycle()
    {
        (Harness h, _) = await MultiplexAsync(streams: 5, sets: 2, NoPins);
        using (h)
        {
            await h.RunAsync(3000);

            h.Active.Should().HaveCount(2);
            int cycle = 3 * 120; // ceil(N / S) * dwell
            for (byte id = 1; id <= 5; id++)
            {
                h.MaxGap(id, 500, 3000).Should().BeLessThanOrEqualTo(cycle + 20, $"stream {id} must be repeated within the budget");
            }
        }
    }

    [Fact]
    public async Task ASetIsNeverReassignedBeforeItsDwellEnded()
    {
        (Harness h, _) = await MultiplexAsync(streams: 5, sets: 2, NoPins);
        using (h)
        {
            await h.RunAsync(3000);

            foreach (IGrouping<int, (int Time, int Slot, byte Id, byte Revision)> perSlot in h.Aired.GroupBy(a => a.Slot))
            {
                List<int> times = perSlot.Select(a => a.Time).ToList();
                times.Zip(times.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap >= 120);
            }
        }
    }

    [Fact]
    public async Task SetsAreStaggeredByDwellOverSets()
    {
        (Harness h, _) = await MultiplexAsync(streams: 4, sets: 2, NoPins);
        using (h)
        {
            await h.RunAsync(400);

            // first change of owner on each set after the start
            List<int> firstSwitch = h.Aired.GroupBy(a => a.Slot).Select(g => g.Skip(1).First().Time).OrderBy(t => t).ToList();
            (firstSwitch[1] - firstSwitch[0]).Should().BeInRange(50, 70);
        }
    }

    [Fact]
    public async Task ChangedStreamIsNextInLineAndIdleStreamsDoNotBecomeOverdue()
    {
        // four streams per set: a normal cycle is 480 ms, far below the overdue time of 1000 ms
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 8, sets: 2);
        using (h)
        {
            await h.RunAsync(5000);
            for (byte id = 1; id <= 8; id++)
            {
                h.MaxGap(id, 1000, 5000).Should().BeLessThan(1000, $"stream {id} must not become overdue");
            }

            byte waiting = Enumerable.Range(1, 8).Select(i => (byte)i).First(id => !h.OnAir.Contains(id));
            int changedAt = h.Elapsed;
            await Update(streams[waiting - 1], waiting, 9);
            await h.RunAsync(500);

            h.Aired.First(a => a.Time >= changedAt && a.Id == waiting && a.Revision == 9).Time.Should().BeLessThanOrEqualTo(changedAt + 130);
            h.Aired.Where(a => a.Time >= changedAt).Take(1).Single().Id.Should().Be(waiting, "the changed stream is next in line");
        }
    }

    [Fact]
    public async Task ChangeOfAStreamOnASetIsReplacedInPlaceAtOnce()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 4, sets: 2);
        using (h)
        {
            await h.RunAsync(300);
            byte onAir = h.OnAir[0];
            int changedAt = h.Elapsed;

            await Update(streams[onAir - 1], onAir, 9);
            await h.SettleAsync();

            h.Aired.Should().Contain(a => a.Id == onAir && a.Revision == 9 && a.Time == changedAt);
        }
    }

    [Fact]
    public async Task AStreamThatChangesWithoutEndCannotStarveTheOthers()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 3, sets: 1);
        using (h)
        {
            byte revision = 1;
            for (int elapsed = 0; elapsed < 6000; elapsed += 10)
            {
                await Update(streams[0], 1, ++revision);
                h.Time.AdvanceMs(10);
                await h.SettleAsync();
            }

            // overdue streams outrank changed ones: the gap stays below the overdue time plus a cycle (< 2 s receiver timeout)
            h.MaxGap(2, 1500, 6000).Should().BeLessThan(1000 + 2 * 120 + 40);
            h.MaxGap(3, 1500, 6000).Should().BeLessThan(1000 + 2 * 120 + 40);
        }
    }

    [Fact]
    public async Task StopInMultiplexModeKeepsTheLastBytesOnAirForAFullDwellBeforeRelease()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 3, sets: 1);
        using (h)
        {
            await h.RunAsync(200);
            byte waiting = Enumerable.Range(1, 3).Select(i => (byte)i).First(id => !h.OnAir.Contains(id));
            await Update(streams[waiting - 1], waiting, 9);
            Task stop = streams[waiting - 1].StopAdvertiseAsync();
            int stoppedAt = h.Elapsed;

            while (!stop.IsCompleted && h.Elapsed < stoppedAt + 1000)
            {
                await h.RunAsync(10);
            }

            stop.IsCompleted.Should().BeTrue();
            int airedAt = h.Aired.First(a => a.Id == waiting && a.Revision == 9).Time;
            (h.Elapsed - airedAt).Should().BeGreaterThanOrEqualTo(120);
            (h.Elapsed - stoppedAt).Should().BeLessThanOrEqualTo(500);
        }
    }

    [Fact]
    public async Task KeepOnAirWaitsUntilTheDataHasBeenOnItsSetForTheRequestedTime()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await Update(a, 0);
        Task hold = a.KeepOnAirAsync(TimeSpan.FromMilliseconds(350));

        await h.SettleAsync();
        h.OnAir.Should().Equal(0);
        hold.IsCompleted.Should().BeFalse();

        h.Time.AdvanceMs(349);
        await h.SettleAsync();
        hold.IsCompleted.Should().BeFalse();

        h.Time.AdvanceMs(1);
        await h.SettleAsync();
        hold.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task KeepOnAirOfDataThatHasBeenOnItsSetForLongCompletesAtOnce()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await Update(a, 0);
        await h.SettleAsync();

        // the time counts from the moment the data got on its set, not from the request
        h.Time.AdvanceMs(5000);
        await h.SettleAsync();
        Task hold = a.KeepOnAirAsync(TimeSpan.FromMilliseconds(350));
        await h.SettleAsync();

        hold.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task KeepOnAirWithoutAnySetCompletesAtOnce()
    {
        using Harness h = new() { Limit = 0 };
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await Update(a, 2);

        a.KeepOnAirAsync(TimeSpan.FromMilliseconds(350)).IsCompleted.Should().BeTrue("with no set nothing can get on air");
    }

    [Fact]
    public async Task KeepOnAirOfAStreamThatIsNotRunningCompletesAtOnce()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = h.Shaper.CreateStream();

        a.KeepOnAirAsync(TimeSpan.FromMilliseconds(350)).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task KeepOnAirKeepsTheSetBeyondTheDwellWhileOtherStreamsWait()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 3, sets: 1);
        using (h)
        {
            await h.RunAsync(200);
            byte waiting = Enumerable.Range(1, 3).Select(i => (byte)i).First(id => !h.OnAir.Contains(id));
            await Update(streams[waiting - 1], waiting, 9);
            Task hold = streams[waiting - 1].KeepOnAirAsync(TimeSpan.FromMilliseconds(350));

            // the data waits for its turn on the only set
            while (!h.Aired.Any(a => a.Id == waiting && a.Revision == 9) && h.Elapsed < 2000)
            {
                await h.RunAsync(10);
            }

            int airedAt = h.Aired.First(a => a.Id == waiting && a.Revision == 9).Time;
            while (!hold.IsCompleted && h.Elapsed < airedAt + 1000)
            {
                // the dwell (120 ms) is over long before, but the set must not go to another stream
                if (h.Elapsed < airedAt + 340)
                {
                    h.OnAir.Should().Equal([waiting], "the data has to stay on its set for the whole hold");
                }

                await h.RunAsync(10);
            }

            hold.IsCompleted.Should().BeTrue();
            (h.Elapsed - airedAt).Should().BeInRange(350, 370);
        }
    }

    [Fact]
    public async Task StreamsLeavingMultiplexModeGetTheirOwnSetsAgain()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 3, sets: 2);
        using (h)
        {
            await h.RunAsync(500);
            streams[2].Dispose();
            await h.RunAsync(200);

            h.OnAir.Should().Equal(1, 2);
            int changedAt = h.Elapsed;
            await Update(streams[0], 1, 9);
            await h.SettleAsync();
            h.Aired.Should().Contain(a => a.Id == 1 && a.Revision == 9 && a.Time == changedAt);
        }
    }

    [Fact]
    public async Task ASetThatFailsDuringRotationIsNotLeftWithOldData()
    {
        (Harness h, _) = await MultiplexAsync(streams: 3, sets: 2, NoPins);
        using (h)
        {
            await h.RunAsync(200);
            FakeAdvertisingSlot failing = h.Active[0];
            failing.UpdateSucceeds = false;
            await h.RunAsync(300);

            failing.OnAir.Should().BeNull();
            failing.Disposed.Should().BeTrue();
        }
    }

    // ------------------------------------------------------------------ pins

    /// <summary>
    /// true if the stream was on a set at every round in the time window
    /// </summary>
    private static async Task<bool> StaysOnAirAsync(Harness h, byte id, int milliseconds)
    {
        for (int elapsed = 0; elapsed < milliseconds; elapsed += 10)
        {
            await h.RunAsync(10);
            if (!h.OnAir.Contains(id))
            {
                return false;
            }
        }

        return true;
    }

    [Fact]
    public async Task RecentlyChangedStreamsArePinnedAsLongAsTheOthersMeetTheBudget()
    {
        // N = 8, S = 4: k = 2 pins keep ceil(6/2) * 120 = 360 ms <= 500 ms, k = 3 would need 600 ms
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 8, sets: 4);
        using (h)
        {
            await h.RunAsync(1500); // nobody is hot any more
            await Update(streams[4], 5, 2);
            h.Time.AdvanceMs(10);
            await Update(streams[5], 6, 2);
            h.Time.AdvanceMs(10);
            await Update(streams[6], 7, 2);
            await h.RunAsync(100); // the three get on air

            // the two most recent changes (6 and 7) are pinned, the oldest one (5) rotates
            (await StaysOnAirAsync(h, 6, 800)).Should().BeTrue();
            h.OnAir.Should().Contain(7);
            (await StaysOnAirAsync(h, 5, 400)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task PinnedStreamIsReplacedInPlaceAtOnce()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 8, sets: 4);
        using (h)
        {
            await h.RunAsync(1500);
            await Update(streams[0], 1, 2);
            await h.RunAsync(300);

            for (byte revision = 3; revision < 8; revision++)
            {
                int changedAt = h.Elapsed;
                await Update(streams[0], 1, revision);
                await h.SettleAsync();
                h.Aired.Should().Contain(a => a.Id == 1 && a.Revision == revision && a.Time == changedAt);
                await h.RunAsync(30);
            }
        }
    }

    [Fact]
    public async Task PinEndsWithTheHotWindow()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 8, sets: 4);
        using (h)
        {
            await h.RunAsync(1500);
            await Update(streams[2], 3, 2);
            await h.RunAsync(100);
            (await StaysOnAirAsync(h, 3, 800)).Should().BeTrue();

            await h.RunAsync(300);

            (await StaysOnAirAsync(h, 3, 1000)).Should().BeFalse("the stream rotates like the others again");
        }
    }

    [Fact]
    public async Task NoStreamIsPinnedWhenTheBudgetOfTheOthersWouldBreak()
    {
        // N = 6, S = 2: one pin would leave ceil(5/1) * 120 = 600 ms > 500 ms for the others
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 6, sets: 2);
        using (h)
        {
            await h.RunAsync(1500);
            await Update(streams[3], 4, 2);
            await h.RunAsync(100);

            (await StaysOnAirAsync(h, 4, 800)).Should().BeFalse();
            for (byte id = 1; id <= 6; id++)
            {
                h.MaxGap(id, 1500, h.Elapsed).Should().BeLessThanOrEqualTo(3 * 120 + 40);
            }
        }
    }

    [Fact]
    public async Task OverloadIsLoggedOnceAndTheRotationStaysFair()
    {
        // N = 8, S = 1: even the fair rotation needs 960 ms > 500 ms, but below the 2 s of the receivers
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 8, sets: 1);
        using (h)
        {
            await h.RunAsync(2000);
            await Update(streams[0], 1, 2);
            await h.RunAsync(4000);

            h.Warnings.Where(w => w.Contains("overloaded")).Should().HaveCount(1);
            for (byte id = 1; id <= 8; id++)
            {
                h.MaxGap(id, 2000, h.Elapsed).Should().BeLessThan(2000);
            }
        }
    }

    // ------------------------------------------------------------------ one stream on one set only

    [Fact]
    public async Task AStreamWhoseTakeoverIsInFlightIsNotAssignedToASecondSet()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 3, sets: 2, NoPins);
        using (h)
        {
            TaskCompletionSource gate = new();
            foreach (FakeAdvertisingSlot slot in h.Active)
            {
                slot.UpdateGate = gate.Task; // every takeover hangs
            }

            await h.RunAsync(300);

            // each stream was handed to at most one set
            h.Slots.Where(s => s.IsActive).SelectMany(s => s.Calls).Where(c => c.Operation == "update").Select(c => c.Data![0])
                .Should().OnlyHaveUniqueItems();
            h.Shaper.FindInvariantViolation().Should().BeNull();

            gate.SetResult();
            await h.RunAsync(600);
            h.Shaper.FindInvariantViolation().Should().BeNull();
            h.MaxOperationsPerSet.Should().Be(1);
        }
    }

    // ------------------------------------------------------------------ set limit

    /// <summary>
    /// Runs the rounds for the given time; a start that is doomed to fail reports its failure only after
    /// <paramref name="failAfterMs"/> (a platform that answers a refused start slowly).
    /// </summary>
    private static async Task RunWithSlowFailuresAsync(Harness h, int milliseconds, int failAfterMs, Func<bool>? stopWhen = null)
    {
        List<(int Due, TaskCompletionSource Gate)> gates = new();
        h.OnCreate = slot =>
        {
            if (slot.StartSucceeds)
            {
                return;
            }

            TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            slot.StartGate = gate.Task;
            gates.Add((h.Elapsed + failAfterMs, gate));
        };

        for (int elapsed = 0; elapsed < milliseconds && stopWhen?.Invoke() != true; elapsed += 10)
        {
            foreach ((int due, TaskCompletionSource gate) in gates.Where(g => g.Due <= h.Elapsed).ToList())
            {
                gate.TrySetResult();
                gates.Remove((due, gate));
            }

            await Task.Yield();
            h.Time.AdvanceMs(10);
            await h.SettleAsync();
        }
    }

    [Fact]
    public async Task DefaultLimitOfSetsIsHighEnoughForManyStreams()
    {
        new AdvertisingShaperOptions().MaxSets.Should().Be(32);

        // 16 streams and a platform without a limit: every stream gets a set of its own, nobody multiplexes
        using Harness h = new();
        for (byte id = 1; id <= 16; id++)
        {
            await h.StartStreamAsync(id, 1);
        }

        await h.RunAsync(3000);

        h.Active.Should().HaveCount(16);
        h.OnAir.Should().Equal(Enumerable.Range(1, 16).Select(i => (byte)i));
        h.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task StreamsBeyondTheMaximumShareTheSetsOfTheMaximum()
    {
        AdvertisingShaperOptions options = new() { MaxSets = 4 };
        (Harness h, _) = await MultiplexAsync(streams: 9, sets: int.MaxValue, options);
        using (h)
        {
            await h.RunAsync(5000);

            h.Active.Should().HaveCount(4, "the configured maximum is never exceeded");
        }
    }

    [Fact]
    public async Task SmallPhoneLimitIsLearnedAndNoStreamIsOverdueWhileProbing()
    {
        // 16 streams on a phone that allows 5 sets: the sixth start fails (slowly, worst case) and is probed again
        // 5 s, 10 s, 20 s, 30 s later. The probes must not take a stream out of the rotation.
        (Harness h, _) = await MultiplexAsync(streams: 16, sets: 5);
        using (h)
        {
            await RunWithSlowFailuresAsync(h, 70000, failAfterMs: 900);

            h.Active.Should().HaveCount(5);
            h.FactoryCalls.Should().BeLessThan(5 + 8, "the limit is learned, the probes are rare");
            for (byte id = 1; id <= 16; id++)
            {
                h.MaxGap(id, 5000, 70000).Should().BeLessThan(800, $"stream {id} must stay within about one rotation cycle while probing");
            }
        }
    }

    [Theory]
    [InlineData(900)]
    [InlineData(1500)]
    public async Task OneStreamMoreThanTheLimitIsNotSilencedByTheProbes(int failAfterMs)
    {
        // 5 streams on a phone with 4 sets: exactly one stream waits, so it is always the stream a probe is started for;
        // it has to stay in the rotation while the probe is waiting for its answer (gaps without it: 1.1 s and 1.7 s)
        (Harness h, _) = await MultiplexAsync(streams: 5, sets: 4);
        using (h)
        {
            await RunWithSlowFailuresAsync(h, 70000, failAfterMs);

            h.Active.Should().HaveCount(4);
            for (byte id = 1; id <= 5; id++)
            {
                int gap = h.MaxGap(id, 5000, 70000);
                gap.Should().BeLessThan(400, $"stream {id} must not reach the receiver timeout of 2 s (gap {gap} ms)");
            }
        }
    }

    [Fact]
    public async Task WithLimitFiveAndSixteenStreamsEveryStreamStaysWithinTheOverdueBound()
    {
        (Harness h, _) = await MultiplexAsync(streams: 16, sets: 5);
        using (h)
        {
            await h.RunAsync(20000);

            // 16 streams on 5 sets: one cycle is ceil(16 / 5) * 120 ms
            for (byte id = 1; id <= 16; id++)
            {
                h.MaxGap(id, 2000, 20000).Should().BeLessThan(1000, $"stream {id}");
            }
        }
    }

    // ------------------------------------------------------------------ blocking platform calls

    [Fact]
    public async Task ASetWhoseCallBlocksDoesNotHoldUpTheRoundForTheOtherSets()
    {
        // two streams, one set each; the update call of the first set never returns (a stuck binder call)
        using Harness h = new(offloadSlotCalls: true);
        IBluetoothLEAdvertiserDevice first = await h.StartStreamAsync(1);
        IBluetoothLEAdvertiserDevice second = await h.StartStreamAsync(2);
        await h.SettleAsync();
        await h.WaitUntilIdleAsync();
        FakeAdvertisingSlot slotOfFirst = h.Slots.Single(s => s.OnAir![0] == 1);
        FakeAdvertisingSlot slotOfSecond = h.Slots.Single(s => s.OnAir![0] == 2);
        using ManualResetEventSlim stuck = new(false);
        slotOfFirst.SyncBlock = stuck;

        try
        {
            // the first stream changes first, then the second one
            await Update(first, 1, 9);
            await Update(second, 2, 9);
            Task round = Task.Run(() => h.SettleAsync());

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            while (slotOfSecond.OnAir!.Length < 2 && watch.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(5);
            }

            // before the change the round hung for as long as the first call blocked
            watch.ElapsedMilliseconds.Should().BeLessThan(500, "the second set must get its data while the first call is still stuck");
            slotOfFirst.OnAir![0].Should().Be(1);
        }
        finally
        {
            stuck.Set();
            first.Dispose();
        }
    }

    // ------------------------------------------------------------------ a new session after a learned limit

    /// <summary>
    /// Runs the rounds until at least <paramref name="sets"/> sets are on air.
    /// </summary>
    /// <returns>the time in ms it took, -1 if it did not happen within <paramref name="maxMs"/></returns>
    private static async Task<int> TimeUntilSetsAsync(Harness h, int sets, int maxMs)
    {
        int start = h.Elapsed;
        while (h.Elapsed - start < maxMs)
        {
            if (h.Active.Count >= sets)
            {
                return h.Elapsed - start;
            }

            await Task.Yield();
            h.Time.AdvanceMs(10);
            await h.SettleAsync();
            await h.WaitUntilIdleAsync();
        }

        return h.Active.Count >= sets ? h.Elapsed - start : -1;
    }

    /// <summary>
    /// Stops all streams, waits until every set is gone and starts the same number of streams again.
    /// </summary>
    private static async Task<List<IBluetoothLEAdvertiserDevice>> RestartAllStreamsAsync(Harness h, List<IBluetoothLEAdvertiserDevice> streams)
    {
        foreach (IBluetoothLEAdvertiserDevice stream in streams)
        {
            _ = stream.StopAdvertiseAsync();
        }

        for (int i = 0; i < 100 && (h.Active.Count > 0 || h.Shaper.StreamCount() > 0); i++)
        {
            h.Time.AdvanceMs(10);
            await h.SettleAsync();
            await h.WaitUntilIdleAsync();
        }

        h.Active.Should().BeEmpty("all streams stopped");
        List<IBluetoothLEAdvertiserDevice> started = new();
        for (byte id = 1; id <= streams.Count; id++)
        {
            IBluetoothLEAdvertiserDevice stream = h.Shaper.CreateStream();
            _ = stream.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [id, 2]);
            started.Add(stream);
        }

        return started;
    }

    [Fact]
    public async Task ANewSessionStartsItsSetsAtOnceAfterTheProbeBackOffHasGrown()
    {
        // limit 5 with 12 streams; the failed probes let the back-off grow to 30 s
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 12, sets: 5);
        using (h)
        {
            await RunWithSlowFailuresAsync(h, 80000, failAfterMs: 50);
            h.Active.Should().HaveCount(5);

            List<IBluetoothLEAdvertiserDevice> again = await RestartAllStreamsAsync(h, streams);
            int begin = h.Elapsed;
            int first = await TimeUntilSetsAsync(h, 1, 20000);
            int all = await TimeUntilSetsAsync(h, 5, 20000) < 0 ? -1 : h.Elapsed - begin; // all sets, counted from the restart

            first.Should().BeInRange(0, 500, "nothing holds back the first set of a new session");
            all.Should().BeInRange(0, 2000, "the sets below the known limit are started one after the other without a back-off");
            again.Should().HaveCount(12);
        }
    }

    [Fact]
    public async Task SetsThatFailedAreCreatedAgainAfterTheShortDelayWhileTheLimitIsKnown()
    {
        (Harness h, _) = await MultiplexAsync(streams: 12, sets: 5);
        using (h)
        {
            await RunWithSlowFailuresAsync(h, 80000, failAfterMs: 50); // the probe back-off is long now
            h.Active.Should().HaveCount(5);

            // wait for the next probe; two sets fail while it waits for its (slow) answer
            int calls = h.FactoryCalls;
            await RunWithSlowFailuresAsync(h, 60000, failAfterMs: 900, stopWhen: () => h.FactoryCalls > calls);
            foreach (FakeAdvertisingSlot slot in h.Active.Take(2))
            {
                slot.UpdateSucceeds = false;
            }

            // the rounds go on with the probe still waiting, the fake answers it after 900 ms
            await RunWithSlowFailuresAsync(h, 60000, failAfterMs: 900, stopWhen: () => h.Active.Count < 5);

            h.Active.Count.Should().BeLessThan(5, "the failed sets were dropped");
            int back = await TimeUntilSetsAsync(h, 5, 40000);
            h.Active.Should().HaveCount(5);
            back.Should().BeInRange(0, 3000, "failed sets are replaced after the restart delay, not after the probe back-off; a probe that fails after sets were lost does not lower the limit");
        }
    }

    [Fact]
    public async Task SlowlyReleasedSetsDoNotKeepTheNewSessionSilentForLong()
    {
        // the platform needs 700 ms to release a stopped set: the first starts of the new session are refused
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams) = await MultiplexAsync(streams: 12, sets: 5);
        using (h)
        {
            h.ReleaseDelayMs = 700;
            await RunWithSlowFailuresAsync(h, 40000, failAfterMs: 50);

            await RestartAllStreamsAsync(h, streams);
            int begin = h.Elapsed;
            int first = await TimeUntilSetsAsync(h, 1, 20000);
            int all = await TimeUntilSetsAsync(h, 5, 20000) < 0 ? -1 : h.Elapsed - begin; // all sets, counted from the restart

            first.Should().BeInRange(0, 2500);
            all.Should().BeInRange(0, 6000, "the limit is not lowered for good by starts that failed because sets were not released yet");
        }
    }

    // ------------------------------------------------------------------ randomised invariants

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public Task RandomisedScenarioKeepsTheInvariants(int seed) => RunRandomScenarioAsync(seed, offloadSlotCalls: false);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public Task RandomisedScenarioWithOffloadedSlotCallsKeepsTheInvariants(int seed) => RunRandomScenarioAsync(seed, offloadSlotCalls: true);

    /// <summary>
    /// Random connect, change, stop, restart and dispose of streams on fake sets with random latency, failures, late
    /// starts, lost sets and a changing set limit, with a fixed seed and manual time. After every step the bookkeeping
    /// is checked, at the end everything is settled and the sets are compared with the newest data of the live streams.
    /// </summary>
    private static async Task RunRandomScenarioAsync(int seed, bool offloadSlotCalls)
    {
        Random random = new(seed);
        using Harness h = new(offloadSlotCalls: offloadSlotCalls) { Limit = random.Next(1, 4) };
        List<TaskCompletionSource<bool>> pendingGates = new(); // appended by the pool threads, taken by the test thread: guarded by gateLock
        object gateLock = new();
        bool chaos = true;

        // every operation of a set is immediate, delayed until the test releases it, or fails at once;
        // the decisions come from a random sequence per set (the operations of one set never overlap), so they do not
        // depend on which thread asks first
        h.OnCreate = slot =>
        {
            Random decisions = new(seed * 1000 + h.Slots.Count);
            slot.Interceptor = _ =>
            {
                int dice = chaos ? decisions.Next(10) : 9;
                if (dice < 3)
                {
                    TaskCompletionSource<bool> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (gateLock)
                    {
                        pendingGates.Add(gate);
                    }

                    return gate.Task;
                }

                return dice == 3 ? Task.FromResult(false) : null;
            };
        };

        const int StreamCount = 6;
        IBluetoothLEAdvertiserDevice[] streams = Enumerable.Range(0, StreamCount).Select(_ => h.Shaper.CreateStream()).ToArray();
        byte[]?[] newest = new byte[]?[StreamCount]; // newest data of a live stream, null if the stream is not live
        byte revision = 0;

        for (int step = 0; step < 500; step++)
        {
            int id = random.Next(StreamCount);
            switch (random.Next(100))
            {
                case < 35:
                    h.Time.AdvanceMs(random.Next(0, 250));
                    break;
                case < 50 when newest[id] != null:
                    newest[id] = [(byte)id, ++revision];
                    await streams[id].UpdateAdvertisedDataAsync(ManufacturerId, newest[id]!);
                    break;
                case < 62 when newest[id] == null:
                    newest[id] = [(byte)id, ++revision];
                    _ = streams[id].StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, newest[id]!);
                    break;
                case < 68 when newest[id] != null:
                    newest[id] = null;
                    _ = streams[id].StopAdvertiseAsync();
                    break;
                case < 71:
                    streams[id].Dispose();
                    newest[id] = null;
                    streams[id] = h.Shaper.CreateStream();
                    break;
                case < 88:
                    lock (gateLock)
                    {
                        if (pendingGates.Count > 0)
                        {
                            int index = random.Next(pendingGates.Count);
                            pendingGates[index].TrySetResult(random.Next(5) != 0);
                            pendingGates.RemoveAt(index);
                        }
                    }

                    break;
                case < 92:
                    // one snapshot: the sets start and stop on pool threads while the test picks one
                    List<FakeAdvertisingSlot> running = h.Active;
                    if (running.Count > 0)
                    {
                        running[random.Next(running.Count)].RaiseLost();
                    }

                    break;
                case < 95:
                    h.Limit = random.Next(0, 5);
                    break;
            }

            await h.SettleAsync();
            h.Shaper.FindInvariantViolation().Should().BeNull($"seed {seed}, step {step}");
            h.MaxOperationsPerSet.Should().BeLessThanOrEqualTo(1, $"seed {seed}, step {step}");
        }

        // settle: no more chaos, everything pending succeeds, enough time for the probes and the stop deadlines
        chaos = false;
        h.Limit = int.MaxValue;
        h.Shaper.Apply(new AdvertisingShaperChange(MaxSets: 8));
        for (int i = 0; i < 700; i++)
        {
            lock (gateLock)
            {
                foreach (TaskCompletionSource<bool> gate in pendingGates)
                {
                    gate.TrySetResult(true);
                }

                pendingGates.Clear();
            }

            h.Time.AdvanceMs(100);
            await h.SettleAsync();
            await h.WaitUntilIdleAsync();
        }

        h.Shaper.FindInvariantViolation().Should().BeNull();
        List<byte[]> live = newest.Where(n => n != null).Select(n => n!).ToList();
        h.Active.Select(s => s.OnAir!).Should().BeEquivalentTo(live, $"seed {seed}: every set carries the newest data of a live stream and no stopped stream is on air");
        h.Active.Should().HaveCount(live.Count, $"seed {seed}: every live stream is on air");

        // dispose everything: no set stays active, also not one that is still starting
        h.Limit = int.MaxValue;
        foreach (IBluetoothLEAdvertiserDevice stream in streams)
        {
            stream.Dispose();
        }

        h.Shaper.Dispose();
        await h.SettleAsync();
        h.Active.Should().BeEmpty();
    }

    // ------------------------------------------------------------------ diagnostics and runtime tuning

    [Fact]
    public async Task LoweringTheMaximumStopsSurplusSetsAndForcesMultiplexing()
    {
        (Harness h, _) = await MultiplexAsync(streams: 3, sets: 8, NoPins);
        using (h)
        {
            h.Active.Should().HaveCount(3);

            h.Shaper.Apply(new AdvertisingShaperChange(MaxSets: 1));
            await h.RunAsync(1000);

            h.Active.Should().HaveCount(1);
            h.Shaper.GetSnapshot().Mode.Should().Be("multiplexing");
            for (byte id = 1; id <= 3; id++)
            {
                h.MaxGap(id, 300, 1000).Should().BeLessThan(500, $"stream {id} still gets on air");
            }

            h.Shaper.FindInvariantViolation().Should().BeNull();
        }
    }

    [Fact]
    public async Task RaisingTheMaximumAllowsGrowthAtOnce()
    {
        using Harness h = new(new AdvertisingShaperOptions { MaxSets = 1 });
        for (byte id = 1; id <= 3; id++)
        {
            await h.StartStreamAsync(id);
        }

        h.Active.Should().HaveCount(1);

        h.Shaper.Apply(new AdvertisingShaperChange(MaxSets: 3));
        await h.SettleAsync(); // no time passes: no probe delay is waited for

        h.Active.Should().HaveCount(3);
        h.Shaper.GetSnapshot().Mode.Should().Be("one set per stream");
    }

    [Fact]
    public async Task MinUpdateIntervalChangesAtRuntimeForConnectedDevices()
    {
        using Harness h = new(new AdvertisingShaperOptions());
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        a.MinUpdateInterval.Should().Be(TimeSpan.FromMilliseconds(20)); // default

        h.Shaper.Apply(new AdvertisingShaperChange(MinUpdateIntervalMs: 100));

        a.MinUpdateInterval.Should().Be(TimeSpan.FromMilliseconds(100)); // the handler reads it on every round
        h.Shaper.GetSnapshot().Settings.MinUpdateIntervalMs.Should().Be(100);
    }

    [Fact]
    public async Task CountersAndStreamDiagnosticsAreRecordedAndCanBeReset()
    {
        using Harness h = new(new AdvertisingShaperOptions());
        h.OnCreate = slot => slot.LastFailure = "starting: AdvertiseFailedTooManyAdvertisers";
        h.Limit = 1;
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await h.StartStreamAsync(2); // the second set cannot be started

        h.Time.AdvanceMs(50);
        await Update(a, 5);
        h.Time.AdvanceMs(50); // the change waits 50 ms before the next round
        await h.SettleAsync();

        AdvertisingShaperSnapshot snapshot = h.Shaper.GetSnapshot();
        snapshot.Counters.SetsStarted.Should().Be(1);
        snapshot.Counters.StartFailures.Should().Be(1);
        snapshot.Counters.LastStartFailure.Should().Contain("TooManyAdvertisers");
        snapshot.Counters.UpdatesDone.Should().BeGreaterThan(0);
        snapshot.SetLimit.Should().Be(1);
        snapshot.Streams.Should().Be(2);
        snapshot.Sets.Should().Be(1);
        AdvertisingStreamInfo info = snapshot.StreamInfos.Single(i => i.LastBytesHex == "05");
        info.HandedCount.Should().BeGreaterThan(0);
        info.LongestDelayMs.Should().BeGreaterThanOrEqualTo(0);

        h.Shaper.Apply(new AdvertisingShaperChange(ResetCounters: true));
        AdvertisingShaperCounters reset = h.Shaper.GetSnapshot().Counters;
        (reset.SetsStarted, reset.StartFailures, reset.UpdatesDone, reset.LastStartFailure).Should().Be((0L, 0L, 0L, (string?)null));
    }

    [Fact]
    public async Task UnchangedDataThatIsHandedToANewSetIsNoDelayOfAChange()
    {
        // the value of the stream never changes; after 100 s its set is lost and the data goes to a new set
        using Harness h = new(new AdvertisingShaperOptions());
        await h.StartStreamAsync(1);
        await h.RunAsync(100000, step: 1000);
        h.Shaper.Apply(new AdvertisingShaperChange(ResetCounters: true));

        h.Active.Single().RaiseLost();
        await h.RunAsync(1000);

        h.Active.Should().HaveCount(1, "the lost set was created again");
        AdvertisingStreamInfo info = h.Shaper.GetSnapshot().StreamInfos.Single();
        info.HandedCount.Should().Be(0, "no changed value was handed over, only the same data again");
        info.LongestDelayMs.Should().Be(0);
        info.AverageDelayMs.Should().Be(0);
    }

    [Fact]
    public async Task TimingsRecordTheSynchronousPartOfSlotCallsAndAreReset()
    {
        using Harness h = new(offloadSlotCalls: true);
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        await h.WaitUntilIdleAsync();
        FakeAdvertisingSlot slot = h.Slots.Single();
        using ManualResetEventSlim stuck = new(false);
        slot.SyncBlock = stuck;
        await Update(a, 1, 9);
        _ = Task.Run(() => h.SettleAsync());
        await Task.Delay(150);
        stuck.Set();
        await h.WaitUntilIdleAsync();

        AdvertisingShaperTimings timings = h.Shaper.GetSnapshot().Timings;
        timings.SyncUpdate.MaxMs.Should().BeGreaterThan(100, "the update call blocked for about 150 ms");
        timings.SyncUpdate.At.Should().NotBeNull();
        timings.SyncStart.Count.Should().BeGreaterThan(0);
        timings.Round.Count.Should().BeGreaterThan(0);

        h.Shaper.Apply(new AdvertisingShaperChange(ResetCounters: true));
        h.Shaper.GetSnapshot().Timings.SyncUpdate.Should().Be(new AdvertisingTimingMax(0, 0, null));
    }

    // ------------------------------------------------------------------ restart of sets (test build tool)

    /// <summary>Starts three streams (payload id 1..3, one set each) on a harness whose sets log their start / stop calls.</summary>
    private static async Task<(Harness Harness, List<IBluetoothLEAdvertiserDevice> Streams, List<string> Log)> ThreeSetsAsync()
    {
        Harness h = new();
        List<string> log = new();
        h.OnCreate = slot => slot.CallLog = op => { lock (log) { log.Add($"{op}:{Array.IndexOf(h.Slots.ToArray(), slot)}"); } };
        List<IBluetoothLEAdvertiserDevice> streams = new();
        for (byte id = 1; id <= 3; id++)
        {
            streams.Add(await h.StartStreamAsync(id));
        }

        lock (log)
        {
            log.Clear();
        }

        return (h, streams, log);
    }

    [Fact]
    public async Task RestartOneSetReplacesOnlyThatSetAndKeepsTheStream()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams, _) = await ThreeSetsAsync();
        using (h)
        {
            FakeAdvertisingSlot old = h.Slots[1];
            await Update(streams[1], 20);
            await h.SettleAsync();

            AdvertisingRestartResult result = await h.Shaper.RestartSetsAsync([1]);
            await h.SettleAsync();

            result.Sets.Should().ContainSingle().Which.Should().Be(new AdvertisingRestartedSet(1, true, true, null));
            old.Disposed.Should().BeTrue();
            old.IsActive.Should().BeFalse();
            h.Slots.Should().HaveCount(4);
            h.Slots[3].Calls.First().Operation.Should().Be("start");
            h.Slots[3].Calls.First().Data.Should().Equal([(byte)20], "the latest telegram, not the first one");
            h.Active.Should().HaveCount(3, "no set is leaked");
            h.OnAir.Should().Equal(1, 3, 20);
            h.Shaper.FindInvariantViolation().Should().BeNull();
            h.Shaper.GetSnapshot().Streams.Should().Be(3);
            h.Shaper.GetSnapshot().StreamInfos[1].SetIndex.Should().Be(1, "the stream keeps its place");
        }
    }

    [Fact]
    public async Task RestartAllSetsStopsEverySetBeforeAnySetIsStartedAgain()
    {
        (Harness h, _, List<string> log) = await ThreeSetsAsync();
        using (h)
        {
            AdvertisingRestartResult result = await h.Shaper.RestartSetsAsync(null);
            await h.SettleAsync();

            result.Sets.Select(s => s.Started).Should().Equal(true, true, true);
            result.Sets.Select(s => s.Set).Should().Equal(0, 1, 2);
            string[] calls;
            lock (log)
            {
                calls = log.ToArray();
            }

            calls.Take(3).Should().OnlyContain(c => c.StartsWith("stop:"));
            calls.Skip(3).Should().OnlyContain(c => c.StartsWith("start:"));
            calls.Should().HaveCount(6);
            h.OnAir.Should().Equal(1, 2, 3);
            h.Slots.Take(3).Should().OnlyContain(s => s.Disposed);
            h.Active.Should().HaveCount(3);
            h.Shaper.FindInvariantViolation().Should().BeNull();
        }
    }

    [Fact]
    public async Task UpdateDuringTheStopOfARestartIsStartedWithTheNewValue()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams, _) = await ThreeSetsAsync();
        using (h)
        {
            TaskCompletionSource stopGate = new();
            h.Slots[0].StopGate = stopGate.Task;
            Task<AdvertisingRestartResult> restart = h.Shaper.RestartSetsAsync([0]);

            await Update(streams[0], 11); // arrives while the old set is being stopped
            stopGate.SetResult();
            AdvertisingRestartResult result = await restart;
            await h.SettleAsync();

            result.Sets.Single().Started.Should().BeTrue();
            h.Slots[3].Calls.First().Data.Should().Equal(11);
            h.OnAir.Should().Equal(2, 3, 11);
        }
    }

    [Fact]
    public async Task UpdateDuringTheStartOfARestartIsHandedOverAfterwards()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams, _) = await ThreeSetsAsync();
        using (h)
        {
            TaskCompletionSource startGate = new();
            h.OnCreate = slot => slot.StartGate = startGate.Task;
            Task<AdvertisingRestartResult> restart = h.Shaper.RestartSetsAsync([2]);

            await Update(streams[2], 33); // the new set is starting with the old value
            await h.SettleAsync();
            h.Slots[3].Calls.Should().ContainSingle("the set is busy: no second operation while the start is open");
            startGate.SetResult();
            await restart;
            await h.SettleAsync();

            h.Slots[3].OnAir.Should().Equal([(byte)33], "no update is lost");
            h.Slots[3].Calls.Select(c => c.Operation).Should().Equal("start", "update");
            h.Shaper.FindInvariantViolation().Should().BeNull();
        }
    }

    [Fact]
    public async Task FailedStartOfARestartIsReportedAndTheSetIsReplacedByTheRounds()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams, _) = await ThreeSetsAsync();
        using (h)
        {
            bool failNext = true;
            h.OnCreate = slot => { slot.StartSucceeds = !failNext; slot.LastFailure = "starting: AdvertiseFailedInternalError"; failNext = false; };

            AdvertisingRestartResult result = await h.Shaper.RestartSetsAsync([1]);

            AdvertisingRestartedSet entry = result.Sets.Single();
            entry.Started.Should().BeFalse();
            entry.Note.Should().Be("starting: AdvertiseFailedInternalError");
            h.Slots[3].Disposed.Should().BeTrue("the failed set is not leaked");
            h.Shaper.GetSnapshot().Sets.Should().Be(2);
            h.Shaper.GetSnapshot().Counters.StartFailures.Should().Be(1);

            h.Time.AdvanceMs(500);
            await h.SettleAsync();
            await h.WaitUntilIdleAsync();
            await h.SettleAsync();

            h.OnAir.Should().Equal(1, 2, 3); // a replacement carries the stream again
            h.Shaper.FindInvariantViolation().Should().BeNull();
        }
    }

    [Fact]
    public async Task DisposeDuringARestartLeavesNoSetOnAir()
    {
        (Harness h, _, _) = await ThreeSetsAsync();
        using (h)
        {
            TaskCompletionSource startGate = new();
            h.OnCreate = slot => slot.StartGate = startGate.Task;
            Task<AdvertisingRestartResult> restart = h.Shaper.RestartSetsAsync([0]);

            h.Shaper.Dispose(); // while the new set is starting
            startGate.SetResult();
            AdvertisingRestartResult result = await restart;

            result.Sets.Single().Started.Should().BeFalse();
            h.Slots.Should().OnlyContain(s => s.Disposed && !s.IsActive);
        }
    }

    [Fact]
    public async Task RestartOfUnknownOrBusySetsIsReportedWithoutTouchingOthers()
    {
        (Harness h, List<IBluetoothLEAdvertiserDevice> streams, _) = await ThreeSetsAsync();
        using (h)
        {
            AdvertisingRestartResult unknown = await h.Shaper.RestartSetsAsync([7]);
            unknown.Sets.Single().Should().Be(new AdvertisingRestartedSet(7, false, false, "no such set"));
            h.Slots.Should().HaveCount(3);

            // a restart waits for an operation in flight on the set and then goes on
            TaskCompletionSource updateGate = new();
            h.Slots[0].UpdateGate = updateGate.Task;
            await Update(streams[0], 9);
            await h.SettleAsync();
            Task<AdvertisingRestartResult> restart = h.Shaper.RestartSetsAsync([0]);
            await Task.Delay(30);
            restart.IsCompleted.Should().BeFalse();
            updateGate.SetResult();

            (await restart).Sets.Single().Started.Should().BeTrue();
        }
    }

    [Fact]
    public async Task AdvertisingSettingsAreReportedAndUsedForNewSets()
    {
        AdvertisingShaperOptions options = new();
        using Harness h = new(options);
        h.Shaper.GetSnapshot().Settings.AdvertisingIntervalMs.Should().Be(0);
        h.Shaper.GetSnapshot().Settings.AdvertisingType.Should().Be(AdvertisingSetType.Connectable);

        h.Shaper.Apply(new AdvertisingShaperChange(AdvertisingIntervalMs: 250, AdvertisingType: AdvertisingSetType.NonConnectable));

        h.Shaper.GetSnapshot().Settings.AdvertisingIntervalMs.Should().Be(250);
        h.Shaper.GetSnapshot().Settings.AdvertisingType.Should().Be(AdvertisingSetType.NonConnectable);
        options.AdvertisingIntervalMs.Should().Be(250, "the platform reads the options when it creates a set");
        await Task.CompletedTask;
    }

    [Fact]
    public void MinUpdateIntervalDefaultsTo20Milliseconds()
        => new AdvertisingShaperOptions().MinUpdateInterval.Should().Be(TimeSpan.FromMilliseconds(20));
}
