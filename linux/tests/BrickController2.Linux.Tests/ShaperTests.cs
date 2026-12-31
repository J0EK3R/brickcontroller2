// Tests of the advertising shaper on the Linux host: the slot on a transport, the failure model, the shaper with one
// hardware set, the on / off switch and the clamp of the number of sets.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.Composition;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests;

public class LinuxAdvertisingSlotTests
{
    private static LinuxAdvertisingSlot Slot(ScriptedTransport transport, AdvertisingInstancePool? pool = null)
        => new(transport, pool ?? new AdvertisingInstancePool(), NullLogger.Instance);

    [Fact]
    public async Task StartTakesTheTopInstanceAndUpdateReplacesTheDataOfTheSameInstance()
    {
        var transport = new ScriptedTransport(5);
        using var slot = Slot(transport);

        (await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1])).Should().BeTrue();
        (await slot.UpdateAsync(0xF0FF, [2])).Should().BeTrue();
        (await slot.UpdateAsync(0xF0FF, [3])).Should().BeTrue();

        slot.IsActive.Should().BeTrue();
        // no remove between the updates: the kernel never has a moment without data
        transport.Snapshot().Should().Equal("set 5 01", "set 5 02", "set 5 03");
    }

    [Fact]
    public async Task StopRemovesTheInstanceReleasesTheNumberAndIsIdempotent()
    {
        var transport = new ScriptedTransport(5);
        var pool = new AdvertisingInstancePool();
        using var slot = Slot(transport, pool);
        await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);

        await slot.StopAsync();
        await slot.StopAsync();

        slot.IsActive.Should().BeFalse();
        transport.Snapshot().Should().Equal("set 5 01", "remove 5");
        pool.Acquire(5).Should().Be(5, "the number went back to the pool");
        (await slot.UpdateAsync(0xF0FF, [9])).Should().BeFalse("a stopped slot does not update");
    }

    [Fact]
    public async Task AnUpdateThatIsStillRunningCannotRecreateTheInstanceAfterTheStop()
    {
        var transport = new ScriptedTransport(5);
        var pool = new AdvertisingInstancePool();
        using var slot = Slot(transport, pool);
        await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);
        var release = new TaskCompletionSource();
        transport.BlockNextSet = release;

        var update = slot.UpdateAsync(0xF0FF, [2]); // runs into the blocked transport call
        await transport.SetEntered.Task;
        var stop = slot.StopAsync();
        await Task.Delay(50);
        release.SetResult();
        await Task.WhenAll(update, stop);

        // the late data command must come BEFORE the remove, so the instance is gone at the end
        transport.Snapshot().Should().Equal("set 5 01", "set 5 02", "remove 5");
        pool.Acquire(5).Should().Be(5, "the number was released only after the remove");
    }

    [Fact]
    public async Task AnUpdateThatWaitedForTheGateDoesNotStartAStoppedSlotAgain()
    {
        var transport = new ScriptedTransport(5);
        using var slot = Slot(transport);
        await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);
        var release = new TaskCompletionSource();
        transport.BlockNextSet = release;
        var first = slot.UpdateAsync(0xF0FF, [2]);
        await transport.SetEntered.Task;
        var second = slot.UpdateAsync(0xF0FF, [3]); // queued behind the first
        var stop = slot.StopAsync();

        release.SetResult();
        await Task.WhenAll(first, stop);

        (await second).Should().BeFalse();
        transport.Snapshot().Should().Equal("set 5 01", "set 5 02", "remove 5");
    }

    [Fact]
    public async Task AdvertiserDeviceWithoutShaperHasNoUpdateStopRace()
    {
        var transport = new ScriptedTransport(5);
        var pool = new AdvertisingInstancePool();
        using var device = new LinuxAdvertiserDevice(transport, pool, NullLogger.Instance);
        await device.StartAdvertiseAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);
        var release = new TaskCompletionSource();
        transport.BlockNextSet = release;

        var update = device.UpdateAdvertisedDataAsync(0xF0FF, [2]);
        await transport.SetEntered.Task;
        var stop = device.StopAdvertiseAsync();
        await Task.Delay(50);
        release.SetResult();
        await Task.WhenAll(update, stop);

        transport.Snapshot().Should().Equal("set 5 01", "set 5 02", "remove 5");
    }

    [Fact]
    public async Task FailedStartReturnsFalseKeepsTheReasonAndDoesNotRaiseLost()
    {
        var transport = new ScriptedTransport { FailSets = new MgmtCommandException(MgmtProtocol.OpAddExtAdvData, 0x03) };
        using var slot = Slot(transport);
        var lost = 0;
        slot.Lost += _ => lost++;

        (await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1])).Should().BeFalse();

        slot.IsActive.Should().BeFalse();
        lost.Should().Be(0);
        slot.Instance.Should().BeNull("the number is given back, a later start takes a fresh one");
    }

    [Theory]
    [InlineData((byte)0x0D)]
    [InlineData((byte)0x0F)]
    [InlineData((byte)0x11)]
    [InlineData((byte)0x12)]
    public async Task AnInstanceTheKernelDroppedRaisesLostOnceAndDeactivatesTheSlot(byte status)
    {
        var transport = new ScriptedTransport();
        using var slot = Slot(transport);
        var lost = 0;
        slot.Lost += _ => lost++;
        await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);
        transport.FailSets = new MgmtCommandException(MgmtProtocol.OpAddExtAdvData, status);

        (await slot.UpdateAsync(0xF0FF, [2])).Should().BeFalse();
        (await slot.UpdateAsync(0xF0FF, [3])).Should().BeFalse();

        slot.IsActive.Should().BeFalse();
        lost.Should().Be(1, "Lost is raised once");
    }

    [Fact]
    public async Task ATimeoutOfTheSocketFailsTheUpdateButKeepsTheSlot()
    {
        var transport = new ScriptedTransport();
        using var slot = Slot(transport);
        var lost = 0;
        slot.Lost += _ => lost++;
        await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);
        transport.FailSets = new TimeoutException();

        (await slot.UpdateAsync(0xF0FF, [2])).Should().BeFalse();

        slot.IsActive.Should().BeTrue();
        lost.Should().Be(0);
        transport.FailSets = null;
        (await slot.UpdateAsync(0xF0FF, [3])).Should().BeTrue("the next call works again");
    }

    [Fact]
    public async Task ARecreatedInstanceGetsItsParametersAgainAfterAFailedDataCommand()
    {
        // the mgmt transport caches "parameters sent" per instance: a failed data command must clear it
        var channel = new FakeMgmtChannel();
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0)!;
        channel.Sent.Clear();
        await transport.SetAsync(5, 0xF0FF, [1], AdvertisingInterval.Low, TxPowerLevel.High);
        channel.FailWithStatus = 0x0D; // the kernel lost the instance
        var act = () => transport.SetAsync(5, 0xF0FF, [2], AdvertisingInterval.Low, TxPowerLevel.High);
        await act.Should().ThrowAsync<MgmtCommandException>();
        channel.FailWithStatus = 0;
        channel.Sent.Clear();

        await transport.SetAsync(5, 0xF0FF, [3], AdvertisingInterval.Low, TxPowerLevel.High);

        channel.Sent.Select(p => BitConverter.ToUInt16(p, 0)).Should().Equal(MgmtProtocol.OpAddExtAdvParams, MgmtProtocol.OpAddExtAdvData);
    }

    [Fact]
    public void TheIntervalFlagBitsMatchTheKernelHeader()
    {
        // include/net/bluetooth/mgmt.h: MGMT_ADV_PARAM_INTERVALS = BIT(14), MGMT_ADV_PARAM_TX_POWER = BIT(15)
        MgmtProtocol.FlagParamIntervals.Should().Be(1u << 14).And.Be(0x4000u);
        MgmtProtocol.FlagParamTxPower.Should().Be(1u << 15).And.Be(0x8000u);
        new MgmtAdvertisingFeatures(0x4000, 31, 5).SupportsIntervals.Should().BeTrue();
        new MgmtAdvertisingFeatures(0x3FFF, 31, 5).SupportsIntervals.Should().BeFalse();
    }
}

public class ShaperWithOneHardwareSetTests
{
    private static LinuxBluetoothLEService Service(ScriptedTransport transport, bool shaper, int sets = 1)
        => new(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport),
            NullLogger<LinuxBluetoothLEService>.Instance, shaper, sets);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(1, 1)]
    [InlineData(7, 7)]
    [InlineData(99, 32)]
    public void TheNumberOfSetsIsClamped(int configured, int expected)
        => LinuxBluetoothLEService.ClampSets(configured).Should().Be(expected);

    [Fact]
    public void ShaperOffCreatesTheAdvertiserDeviceOfToday()
    {
        var advertiser = Service(new ScriptedTransport(), shaper: false).CreateBluetoothLEAdvertiserDevice();

        advertiser.Should().BeOfType<LinuxAdvertiserDevice>();
    }

    [Fact]
    public void ShaperOnCreatesAStreamAndReportsItsSettings()
    {
        var service = Service(new ScriptedTransport(), shaper: true, sets: 3);

        var advertiser = service.CreateBluetoothLEAdvertiserDevice();

        advertiser.Should().NotBeOfType<LinuxAdvertiserDevice>();
        service.UseShaper.Should().BeTrue();
        service.AdvertisingSets.Should().Be(3);
    }

    /// <summary>
    /// Pins the finding of task 238: a controller without extended advertising (Raspberry Pi) sends an instance only every
    /// 100..150 ms whatever interval is requested, so without the shaper a device gets about 8 telegrams per second and the
    /// MK6.0 does not follow. Every data update restarts the advertising and sends at once, so the shaper (short dwell, one
    /// set, rotating over the streams) is what raises the number of commands, and with them the telegrams on air.
    /// </summary>
    /// <remarks>
    /// The shaper is observed by what it does, not by a fixed time window. The test project runs its classes in parallel, and
    /// with the thread pool full of the work of other tests the pump of the shaper (a pool task) is scheduled late: in the full
    /// suite a 1.5 s wait was seen to take 2 s with 26 work items queued, and the shaper had sent only 2 commands in that time.
    /// A count in a fixed window therefore measured the pool, not the shaper. Without the shaper nothing can add commands, so a
    /// fixed window is still right for it; with the shaper the test waits (generously) until the set was restarted more often
    /// than the keep-alive alone could explain, checks that it keeps being restarted, and checks the rate on the timestamps of the
    /// transport itself (the shortest run of six commands), so that a shaper that is clearly too slow still fails.
    /// </remarks>
    [Fact]
    public async Task OnlyTheShaperRepeatsTheTelegramsOfTwoDevicesOftenEnough()
    {
        async Task<(ScriptedTransport Transport, IBluetoothLEAdvertiserDevice[] Streams)> StartTwoAsync(bool shaper)
        {
            var transport = new ScriptedTransport(5);
            var service = Service(transport, shaper: shaper, sets: 1);
            var streams = Enumerable.Range(0, 2).Select(_ => service.CreateBluetoothLEAdvertiserDevice()!).ToArray();
            for (var i = 0; i < streams.Length; i++)
            {
                await streams[i].StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.High, 0xFFF0, [(byte)(i + 1)]);
            }

            return (transport, streams);
        }

        static int Commands(ScriptedTransport transport) => transport.Snapshot().Count(l => l.StartsWith("set", StringComparison.Ordinal));

        var (plainTransport, plainStreams) = await StartTwoAsync(shaper: false);
        await Task.Delay(1500);
        var withoutShaper = Commands(plainTransport);
        foreach (var stream in plainStreams)
        {
            stream.Dispose();
        }

        var (shapedTransport, shapedStreams) = await StartTwoAsync(shaper: true);
        var repeated = await Wait.UntilAsync(() => Commands(shapedTransport) > 12, timeoutMs: 20000);
        var reached = Commands(shapedTransport);
        var keepsGoing = await Wait.UntilAsync(() => Commands(shapedTransport) > reached, timeoutMs: 20000);
        // the RATE, on the timestamps of the transport: six consecutive commands (five dwells) take 0.2 s with the 40 ms dwell; with a
        // dwell 25 times too long they take 5 s. The shortest such run is looked at, so a stall of the thread pool in between (which
        // delays the commands and then lets them catch up) cannot fail the test, but a shaper that is too slow always does.
        var fastestSix = shapedTransport.ShortestSpanOf(6);
        foreach (var stream in shapedStreams)
        {
            stream.Dispose();
        }

        withoutShaper.Should().BeLessThanOrEqualTo(4, "one command per device start, the keep-alive lives in the transport");
        repeated.Should().BeTrue("a 40 ms dwell restarts the one set about 25 times per second, far more often than 12 times");
        keepsGoing.Should().BeTrue("the shaper keeps restarting the set");
        fastestSix.Should().NotBeNull();
        fastestSix!.Value.Should().BeLessThan(TimeSpan.FromSeconds(1.5), "the dwell of 40 ms restarts the set about 25 times per second");
    }

    [Fact]
    public async Task ThreeStreamsShareOneKernelInstanceAndTheLastValueOfEachWins()
    {
        var transport = new ScriptedTransport(5);
        var service = Service(transport, shaper: true, sets: 1);
        var streams = Enumerable.Range(0, 3).Select(_ => service.CreateBluetoothLEAdvertiserDevice()!).ToArray();

        for (var i = 0; i < streams.Length; i++)
        {
            await streams[i].StartAdvertiseAsync(AdvertisingInterval.Low, TxPowerLevel.High, (ushort)(0xF000 + i), [(byte)(0x10 * (i + 1))]);
        }

        // the shaper rotates the one set over the streams: every stream's telegram must reach the transport
        bool Seen(string payload) => transport.Snapshot().Any(l => l.EndsWith(payload, StringComparison.Ordinal));
        for (var round = 0; round < 3 && !(Seen("10") && Seen("20") && Seen("30")); round++)
        {
            await Task.Delay(1500);
        }

        var log = transport.Snapshot();
        Seen("10").Should().BeTrue();
        Seen("20").Should().BeTrue();
        Seen("30").Should().BeTrue();
        log.Where(l => l.StartsWith("set", StringComparison.Ordinal)).Select(l => l.Split(' ')[1]).Distinct()
            .Should().ContainSingle("only one kernel instance number is used for one hardware set");
        foreach (var stream in streams)
        {
            stream.Dispose();
        }
    }
}

/// <summary>
/// The Linux dwell setting: shorter than the shared default, clamped, and not changing the shared options.
/// </summary>
public class DwellTests
{
    [Theory]
    [InlineData(0, 20)]
    [InlineData(40, 40)]
    [InlineData(5000, 1000)]
    public void TheDwellIsClamped(int configured, int expected) => LinuxBluetoothLEService.ClampDwell(configured).Should().Be(expected);

    [Fact]
    public void LinuxDefaultsToFortyMillisecondsAndTheSettingReachesTheShaper()
    {
        var transport = new ScriptedTransport();
        LinuxBluetoothLEService Create(int? dwell) => dwell is { } d
            ? new(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport), NullLogger<LinuxBluetoothLEService>.Instance, true, 1, d)
            : new(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport), NullLogger<LinuxBluetoothLEService>.Instance, true);

        Create(null).AdvertisingDwellMs.Should().Be(40);
        Create(75).AdvertisingDwellMs.Should().Be(75);
        // Android and every other user of the options keep the shared default
        new AdvertisingShaperOptions().Dwell.Should().Be(TimeSpan.FromMilliseconds(120));
        new LinuxHostOptions().AdvertisingDwellMs.Should().Be(40);
    }
}

/// <summary>
/// The two kinds of telegrams of the shaper on the Linux host: the kind decides whether the AD data carries a Flags field,
/// and both kinds work with a single hardware set.
/// </summary>
public class AdvertisingKindOnLinuxTests
{
    /// <summary>
    /// Offset of the AD data inside a management "Add Extended Advertising Data" packet: 6 bytes header, then
    /// instance, data length and scan response length.
    /// </summary>
    private const int AdDataOffset = 9;

    private static byte[] AdDataOf(FakeMgmtChannel channel)
    {
        var packet = channel.Sent.Last(p => BitConverter.ToUInt16(p, 0) == MgmtProtocol.OpAddExtAdvData);
        return packet[AdDataOffset..];
    }

    [Fact]
    public async Task AWhitenedTelegramGoesOutWithoutFlagsAndARev2TelegramWithFlags()
    {
        var channel = new FakeMgmtChannel();
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0)!;

        await transport.SetAsync(5, 0xFFF0, [0xAA, 0xBB], AdvertisingInterval.Low, TxPowerLevel.High);
        AdDataOf(channel).Should().Equal(0x05, 0xFF, 0xF0, 0xFF, 0xAA, 0xBB);

        await transport.SetAsync(5, CaDAProtocol.ManufacturerID, new byte[16], AdvertisingInterval.Low, TxPowerLevel.High);
        AdDataOf(channel).Take(3).Should().Equal(0x02, 0x01, 0x06);
    }

    [Fact]
    public async Task BothKindsShareTheOneHardwareSetAndBothReachTheTransport()
    {
        var transport = new ScriptedTransport(5);
        var service = new LinuxBluetoothLEService(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport),
            NullLogger<LinuxBluetoothLEService>.Instance, useShaper: true, advertisingSets: 1);
        var whitened = service.CreateBluetoothLEAdvertiserDevice()!;
        var rev2 = service.CreateBluetoothLEAdvertiserDevice()!;

        await whitened.StartAdvertiseAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xFFF0, [0x11]);
        await rev2.StartAdvertiseAsync(AdvertisingInterval.Low, TxPowerLevel.High, CaDAProtocol.ManufacturerID, Enumerable.Repeat((byte)0x22, 16).ToArray());

        // one set: the two kinds take turns, so both telegrams must show up on the single kernel instance
        bool Seen(string payload) => transport.Snapshot().Any(l => l.Contains(payload, StringComparison.Ordinal));
        for (var round = 0; round < 6 && !(Seen("11") && Seen("2222")); round++)
        {
            await Task.Delay(1000);
        }

        Seen("11").Should().BeTrue("the whitened telegram was advertised");
        Seen("2222").Should().BeTrue("the Rev2 telegram was advertised");
        transport.Snapshot().Where(l => l.StartsWith("set", StringComparison.Ordinal)).Select(l => l.Split(' ')[1]).Distinct()
            .Should().ContainSingle("one hardware set means one kernel instance number");
        whitened.Dispose();
        rev2.Dispose();
    }
}
