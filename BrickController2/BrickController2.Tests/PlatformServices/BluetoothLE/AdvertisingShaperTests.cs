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
    /// Shaper with fake sets. The fake platform offers at most <see cref="Limit"/> running sets.
    /// </summary>
    private sealed class Harness : IDisposable
    {
        public ManualTimeProvider Time { get; } = new();
        public List<FakeAdvertisingSlot> Slots { get; } = new();
        public int Limit { get; set; } = int.MaxValue;
        public int FactoryCalls { get; private set; }
        public AdvertisingShaper Shaper { get; }

        public Harness(AdvertisingShaperOptions? options = null, bool runPump = false)
        {
            Shaper = new AdvertisingShaper(CreateSlot, options ?? new AdvertisingShaperOptions(), NullLogger.Instance, Time, runPump);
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

            return delay;
        }

        /// <summary>Starts a stream (payload is one byte) and runs the rounds.</summary>
        public async Task<IBluetoothLEAdvertiserDevice> StartStreamAsync(byte value)
        {
            IBluetoothLEAdvertiserDevice stream = Shaper.CreateStream();
            Task start = stream.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, ManufacturerId, [value]);
            await SettleAsync();
            await start;
            return stream;
        }

        public void Dispose() => Shaper.Dispose();
    }

    private static Task Update(IBluetoothLEAdvertiserDevice stream, byte value)
        => stream.UpdateAdvertisedDataAsync(ManufacturerId, [value]);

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
}
