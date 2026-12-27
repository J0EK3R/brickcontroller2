// Tests of the advertising shaper with two kinds of sets (non-connectable and connectable): both kinds share one set limit,
// a set never carries a telegram of the other kind and neither kind starves the other.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// Mixed load tests: normal telegrams (2 bytes, manufacturer id 0xFFF0) need non-connectable sets, CaDA Rev2 telegrams
/// (16 bytes, manufacturer id 0xC200) need connectable sets. Uses the harness of <see cref="AdvertisingShaperTests"/>.
/// </summary>
public partial class AdvertisingShaperTests
{
    private const ushort Rev2ManufacturerId = 0xC200;

    /// <summary>A telegram of the CaDA Rev2 encoder: 16 bytes, first byte the id, second byte the revision.</summary>
    private static byte[] Rev2Telegram(byte id, byte revision = 1) => new byte[16].Select((_, i) => i == 0 ? id : i == 1 ? revision : (byte)0).ToArray();

    /// <summary>Starts a stream with a Rev2 telegram and runs the rounds.</summary>
    private static async Task<IBluetoothLEAdvertiserDevice> StartRev2Async(Harness h, byte id)
    {
        IBluetoothLEAdvertiserDevice stream = h.Shaper.CreateStream();
        Task start = stream.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, Rev2ManufacturerId, Rev2Telegram(id));
        await h.SettleAsync();
        await start;
        return stream;
    }

    /// <summary>Lets the time pass in steps of 10 ms and checks after every round that no set ever got a telegram of the other kind.</summary>
    private static async Task RunCheckedAsync(Harness h, int milliseconds)
    {
        for (int elapsed = 0; elapsed < milliseconds; elapsed += 10)
        {
            h.Time.AdvanceMs(10);
            await h.SettleAsync();
            h.Shaper.FindInvariantViolation().Should().BeNull($"at {h.Elapsed} ms");
            h.Slots.SelectMany(s => s.KindViolations).Should().BeEmpty($"at {h.Elapsed} ms");
        }
    }

    private static int SetsOf(Harness h, AdvertisingKind kind) => h.Active.Count(s => s.Kind == kind);

    /// <summary>true if a set of the given kind carries the telegram of the stream (first byte = id)</summary>
    private static bool IsOnAir(Harness h, AdvertisingKind kind, byte id) => h.Active.Any(s => s.Kind == kind && s.OnAir![0] == id);

    [Fact]
    public async Task Kind_StartsConnectableSetForRev2AndNonConnectableSetForOthers()
    {
        using Harness h = new();

        await h.StartStreamAsync(1);
        await StartRev2Async(h, 2);

        h.Slots.Should().HaveCount(2);
        h.Slots.Single(s => s.OnAir![0] == 1).Kind.Should().Be(AdvertisingKind.NonConnectable);
        h.Slots.Single(s => s.OnAir![0] == 2).Kind.Should().Be(AdvertisingKind.Connectable);
        h.Slots.SelectMany(s => s.KindViolations).Should().BeEmpty();
    }

    [Fact]
    public async Task Kind_MixedLoadWithFewerSetsThanDevicesServesBothKinds()
    {
        using Harness h = new() { Limit = 3 };
        for (byte id = 1; id <= 4; id++)
        {
            await h.StartStreamAsync(id);
        }

        await StartRev2Async(h, 5);
        await StartRev2Async(h, 6);
        await RunCheckedAsync(h, 4000);

        h.Active.Should().HaveCount(3);
        SetsOf(h, AdvertisingKind.Connectable).Should().Be(1);
        SetsOf(h, AdvertisingKind.NonConnectable).Should().Be(2);
        foreach (byte id in new byte[] { 1, 2, 3, 4, 5, 6 })
        {
            h.Aired.Should().Contain(a => a.Id == id);
            h.MaxGap(id, 1500, 4000).Should().BeLessThanOrEqualTo(600, $"stream {id} repeats within the budget");
        }
    }

    [Fact]
    public async Task Kind_FreeSetIsNeverGivenToAStreamOfTheOtherKind()
    {
        using Harness h = new() { Limit = 2 };
        IBluetoothLEAdvertiserDevice rev2 = await StartRev2Async(h, 1);
        await h.StartStreamAsync(2);
        await h.StartStreamAsync(3); // queues behind the one normal set
        FakeAdvertisingSlot connectable = h.Slots.Single(s => s.Kind == AdvertisingKind.Connectable);

        _ = rev2.StopAdvertiseAsync(); // completes with the manual clock
        await RunCheckedAsync(h, 1500);

        // the connectable set was never used for a normal telegram, the normal streams get a set of their own kind
        connectable.Calls.Where(c => c.Data != null).Should().OnlyContain(c => c.Data!.Length == 16);
        h.Active.Should().OnlyContain(s => s.Kind == AdvertisingKind.NonConnectable);
        h.Active.Should().HaveCount(2);
    }

    [Fact]
    public async Task Kind_NormalSetsAreConvertedForARev2StreamWhenTheLimitIsReached()
    {
        using Harness h = new() { Limit = 3 };
        for (byte id = 1; id <= 3; id++)
        {
            await h.StartStreamAsync(id);
        }

        await StartRev2Async(h, 9); // the platform refuses the fourth set, the limit is learned
        int startedAt = h.Elapsed;
        int airedAt = -1;
        while (airedAt < 0 && h.Elapsed - startedAt < 4500)
        {
            await RunCheckedAsync(h, 10);
            airedAt = IsOnAir(h, AdvertisingKind.Connectable, 9) ? h.Elapsed : -1;
        }

        airedAt.Should().BeGreaterThan(0, "the Rev2 stream gets a set");
        (airedAt - startedAt).Should().BeLessThan(1000, "a set is converted, the probe back-off of 5 s is not awaited");
        SetsOf(h, AdvertisingKind.NonConnectable).Should().Be(2, "the donor kind keeps its other sets");
    }

    [Fact]
    public async Task Kind_Rev2SetsAreConvertedForANormalStreamWhenTheLimitIsReached()
    {
        using Harness h = new() { Limit = 2 };
        await StartRev2Async(h, 1);
        await StartRev2Async(h, 2);
        await h.StartStreamAsync(7); // refused: the limit is learned
        await RunCheckedAsync(h, 1500);

        IsOnAir(h, AdvertisingKind.NonConnectable, 7).Should().BeTrue();
        SetsOf(h, AdvertisingKind.Connectable).Should().Be(1, "the donor kind keeps one set");
        h.MaxGap(1, 600, 1500).Should().BeLessThanOrEqualTo(600);
        h.MaxGap(2, 600, 1500).Should().BeLessThanOrEqualTo(600);
    }

    [Fact]
    public async Task Kind_SingleSetIsSharedByBothKinds()
    {
        using Harness h = new() { Limit = 1 };
        await h.StartStreamAsync(1);
        await StartRev2Async(h, 2);

        await RunCheckedAsync(h, 8000);

        h.Active.Should().HaveCountLessThanOrEqualTo(1);
        h.Aired.Count(a => a.Id == 1).Should().BeGreaterThan(2, "the normal stream is on air again and again");
        h.Aired.Count(a => a.Id == 2).Should().BeGreaterThan(2, "so is the Rev2 stream");
        h.Warnings.Should().Contain(w => w.Contains("single advertising set"));
    }

    [Fact]
    public async Task Kind_FailedStartOfTheOtherKindLowersTheLimitAndIsServedByConversion()
    {
        using Harness h = new() { Limit = 2 };
        await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);

        await StartRev2Async(h, 5); // the platform refuses the third set
        await RunCheckedAsync(h, 1500);

        h.FactoryCalls.Should().Be(4, "two sets, one refused start, one set after the conversion");
        IsOnAir(h, AdvertisingKind.Connectable, 5).Should().BeTrue();
        h.Active.Should().HaveCount(2);
    }

    [Fact]
    public async Task Kind_NoStartWhileTheRetiredSetIsNotStopped()
    {
        using Harness h = new() { Limit = 2 };
        await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        await h.StartStreamAsync(3); // refused: limit 2, stream 3 waits
        TaskCompletionSource gate = new();
        h.Slots[0].StopGate = gate.Task;
        h.Slots[1].StopGate = gate.Task;
        int factoryCalls = h.FactoryCalls;

        await StartRev2Async(h, 9);
        await RunCheckedAsync(h, 500);

        h.Slots.Take(2).Count(s => s.Calls.Any(c => c.Operation == "stop")).Should().Be(1, "one set is taken from the normal kind");
        h.FactoryCalls.Should().Be(factoryCalls, "the platform has not released the set yet, so no start is tried");
        gate.SetResult();
        await RunCheckedAsync(h, 500);

        IsOnAir(h, AdvertisingKind.Connectable, 9).Should().BeTrue();
        h.FactoryCalls.Should().Be(factoryCalls + 1);
    }

    [Fact]
    public async Task Kind_SlowReleaseOfTheRetiredSetDoesNotLowerTheLimit()
    {
        using Harness h = new() { Limit = 2, ReleaseDelayMs = 150 };
        await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        await h.StartStreamAsync(3); // refused: limit 2

        await StartRev2Async(h, 9);
        await RunCheckedAsync(h, 2000);

        IsOnAir(h, AdvertisingKind.Connectable, 9).Should().BeTrue("the start is repeated after the platform released the set");
        h.Active.Should().HaveCount(2);
        h.Aired.Should().Contain(a => a.Id == 3, "the waiting normal stream still gets its turns");
    }

    [Fact]
    public async Task Kind_ChangeOfKindOnAStreamWithASetMovesItToASetOfTheNewKind()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice stream = await h.StartStreamAsync(1);
        FakeAdvertisingSlot first = h.Slots.Single();

        await stream.UpdateAdvertisedDataAsync(Rev2ManufacturerId, Rev2Telegram(1, 2));
        await RunCheckedAsync(h, 600);

        first.Kind.Should().Be(AdvertisingKind.NonConnectable);
        first.IsActive.Should().BeFalse("the old set is stopped as surplus");
        h.Active.Should().ContainSingle().Which.Kind.Should().Be(AdvertisingKind.Connectable);
        h.Active.Single().OnAir.Should().Equal(Rev2Telegram(1, 2));

        await stream.UpdateAdvertisedDataAsync(ManufacturerId, [1, 3]);
        await RunCheckedAsync(h, 600);

        h.Active.Should().ContainSingle().Which.Kind.Should().Be(AdvertisingKind.NonConnectable);
        h.Active.Single().OnAir.Should().Equal(1, 3);
    }

    [Fact]
    public async Task Kind_ChangeOfKindWhileAnUpdateIsInFlightNeverPutsTheNewDataOnTheOldSet()
    {
        using Harness h = new();
        IBluetoothLEAdvertiserDevice stream = await h.StartStreamAsync(1);
        FakeAdvertisingSlot first = h.Slots.Single();
        TaskCompletionSource gate = new();
        first.UpdateGate = gate.Task;
        await Update(stream, 1, 2);
        await h.SettleAsync(); // the update hangs

        await stream.UpdateAdvertisedDataAsync(Rev2ManufacturerId, Rev2Telegram(1, 3));
        await RunCheckedAsync(h, 300);
        gate.SetResult();
        await RunCheckedAsync(h, 600);

        first.KindViolations.Should().BeEmpty();
        h.Active.Should().ContainSingle().Which.Kind.Should().Be(AdvertisingKind.Connectable);
        h.Active.Single().OnAir.Should().Equal(Rev2Telegram(1, 3));
    }

    [Fact]
    public async Task Kind_StoppingTheLastRev2StreamStopsTheConnectableSet()
    {
        using Harness h = new();
        await h.StartStreamAsync(1);
        IBluetoothLEAdvertiserDevice rev2 = await StartRev2Async(h, 2);
        FakeAdvertisingSlot connectable = h.Slots.Single(s => s.Kind == AdvertisingKind.Connectable);
        _ = rev2.StopAdvertiseAsync();

        await RunCheckedAsync(h, 800);

        connectable.IsActive.Should().BeFalse();
        connectable.Calls.Select(c => c.Operation).Should().Contain("stop");
        h.OnAir.Should().Equal(1);
    }

    [Fact]
    public async Task Kind_HoldOfARev2StreamWithoutASetOfItsKindEndsAtOnce()
    {
        using Harness h = new() { Limit = 1 };
        await h.StartStreamAsync(1);
        IBluetoothLEAdvertiserDevice rev2 = await StartRev2Async(h, 2); // refused: no connectable set

        Task hold = rev2.KeepOnAirAsync(TimeSpan.FromSeconds(1));

        hold.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Kind_HoldProtectsASetFromBeingTakenForTheOtherKind()
    {
        using Harness h = new() { Limit = 2 };
        IBluetoothLEAdvertiserDevice r1 = await StartRev2Async(h, 1);
        IBluetoothLEAdvertiserDevice r2 = await StartRev2Async(h, 2);
        Task hold1 = r1.KeepOnAirAsync(TimeSpan.FromMilliseconds(900));
        Task hold2 = r2.KeepOnAirAsync(TimeSpan.FromMilliseconds(900));

        await h.StartStreamAsync(7); // refused: limit 2
        await RunCheckedAsync(h, 600);

        IsOnAir(h, AdvertisingKind.NonConnectable, 7).Should().BeFalse("both connectable sets are held");
        h.Slots.Where(s => s.Kind == AdvertisingKind.Connectable).SelectMany(s => s.Calls).Should().NotContain(c => c.Operation == "stop");
        hold1.IsCompleted.Should().BeFalse();

        await RunCheckedAsync(h, 800);

        hold1.IsCompleted.Should().BeTrue();
        hold2.IsCompleted.Should().BeTrue();
        IsOnAir(h, AdvertisingKind.NonConnectable, 7).Should().BeTrue();
    }

    [Fact]
    public async Task Kind_PinnedStreamKeepsItsSetWhenASetIsTakenForTheOtherKind()
    {
        using Harness h = new() { Limit = 3 };
        List<IBluetoothLEAdvertiserDevice> streams = new();
        for (byte id = 1; id <= 4; id++)
        {
            streams.Add(await h.StartStreamAsync(id)); // the fourth one waits: limit learned
        }

        await RunCheckedAsync(h, 3000); // nothing is hot any more
        await Update(streams[0], 1, 9); // stream 1 becomes hot and is pinned to a set
        await RunCheckedAsync(h, 300);
        FakeAdvertisingSlot pinnedSet = h.Slots.Single(s => s.IsActive && s.OnAir![0] == 1);

        await StartRev2Async(h, 9);
        await RunCheckedAsync(h, 450);

        IsOnAir(h, AdvertisingKind.Connectable, 9).Should().BeTrue("a set of another stream is taken");
        pinnedSet.IsActive.Should().BeTrue();
        pinnedSet.OnAir![0].Should().Be(1);
        pinnedSet.Calls.Select(c => c.Operation).Should().NotContain("stop");
    }

    [Theory]
    [InlineData(900)]
    [InlineData(950)]
    [InlineData(1000)]
    [InlineData(1010)] // the retire came just before the stop: the stop telegram must still get a set
    public async Task Kind_StopTelegramOfTheOnlySetIsNotCutShortByARetire(int stopAtMs)
    {
        using Harness h = new() { Limit = 1, ReleaseDelayMs = 150 }; // the platform releases a stopped set slowly
        IBluetoothLEAdvertiserDevice normal = await h.StartStreamAsync(1);
        await StartRev2Async(h, 2); // refused: waits for the single set
        await RunCheckedAsync(h, stopAtMs); // around the time the Rev2 stream becomes overdue and may take the set

        await Update(normal, 1, 5); // the stop telegram
        Task stop = normal.StopAdvertiseAsync();
        bool stopTelegramAiredWhenReleased = false;
        for (int step = 0; step < 200 && !stop.IsCompleted; step++)
        {
            await RunCheckedAsync(h, 10);
            stopTelegramAiredWhenReleased = stop.IsCompleted && h.Aired.Any(a => a.Id == 1 && a.Revision == 5);
        }

        stop.IsCompleted.Should().BeTrue();
        stopTelegramAiredWhenReleased.Should().BeTrue("the stop is only released after the stop telegram was on a set");
        await RunCheckedAsync(h, 2000);
        IsOnAir(h, AdvertisingKind.Connectable, 2).Should().BeTrue("the Rev2 stream gets the set afterwards");
    }
}
