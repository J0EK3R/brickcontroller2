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
        public List<FakeAdvertisingSlot> Slots { get; } = new();
        public int Limit { get; set; } = int.MaxValue;
        public int FactoryCalls { get; private set; }
        public AdvertisingShaper Shaper { get; }

        /// <summary>every payload that was handed to a set: time in ms since the start, set number, id (first byte), revision (second byte)</summary>
        public List<(int Time, int Slot, byte Id, byte Revision)> Aired { get; } = new();

        private readonly long _start;
        private readonly List<int> _recorded = new();

        /// <summary>warnings written by the shaper</summary>
        public List<string> Warnings { get; } = new();

        public Harness(AdvertisingShaperOptions? options = null, bool runPump = false)
        {
            Shaper = new AdvertisingShaper(CreateSlot, options ?? new AdvertisingShaperOptions(), new WarningCollector(Warnings), Time, runPump);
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

                foreach (FakeAdvertisingSlot.Call call in Slots[i].Calls.Skip(_recorded[i]))
                {
                    // a start that failed never got the payload on air
                    if (call.Data != null && Slots[i].StartSucceeds)
                    {
                        Aired.Add((Elapsed, i, call.Data[0], call.Data.Length > 1 ? call.Data[1] : (byte)0));
                    }
                }

                _recorded[i] = Slots[i].Calls.Count;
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
            FakeAdvertisingSlot slot = new() { StartSucceeds = Slots.Count(s => s.IsActive) < Limit };
            Slots.Add(slot);
            return slot;
        }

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
    public async Task UpdateNeverWaitsForASlot()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice a = await h.StartStreamAsync(1);
        TaskCompletionSource gate = new();
        h.Slots.Single().UpdateGate = gate.Task;
        await Update(a, 2);
        Task round = h.Shaper.TickAsync(); // the set is hanging inside the update

        Task update = Update(a, 3);

        update.IsCompleted.Should().BeTrue();
        round.IsCompleted.Should().BeFalse();
        gate.SetResult();
        await round;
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
}
