// Tests of the advertising shaper on the Linux host: the slot on a transport, the failure model, the shaper with one
// hardware set, the on / off switch and the clamp of the number of sets.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.Composition;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Transport that records what the slot sends and can be told to fail.
/// </summary>
internal sealed class ScriptedTransport(int max = 5) : IAdvertisingTransport
{
    private readonly object _lock = new();

    /// <summary>One entry per command: "set N payload-hex" or "remove N".</summary>
    public List<string> Log { get; } = [];

    /// <summary>Exception thrown by the next Set calls while it is not null.</summary>
    public Exception? FailSets { get; set; }

    /// <summary>Intervals the slot asked for.</summary>
    public List<AdvertisingInterval> Intervals { get; } = [];

    public string Name => "scripted";

    public int MaxInstances => max;

    /// <summary>When set, the next Set call signals <see cref="SetEntered"/> and then waits for this task before it takes effect.</summary>
    public TaskCompletionSource? BlockNextSet { get; set; }

    /// <summary>Completed when a blocked Set call has been entered.</summary>
    public TaskCompletionSource SetEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task SetAsync(int instance, ushort manufacturerId, byte[] data, AdvertisingInterval interval, TxPowerLevel txPower)
    {
        var block = BlockNextSet;
        if (block is not null)
        {
            BlockNextSet = null;
            SetEntered.TrySetResult();
            await block.Task.ConfigureAwait(false);
        }

        lock (_lock)
        {
            Intervals.Add(interval);
            if (FailSets is { } failure)
            {
                throw failure;
            }

            Log.Add($"set {instance} {Convert.ToHexString(data)}");
        }
    }

    public Task RemoveAsync(int instance)
    {
        lock (_lock)
        {
            Log.Add($"remove {instance}");
        }

        return Task.CompletedTask;
    }

    public string[] Snapshot()
    {
        lock (_lock)
        {
            return Log.ToArray();
        }
    }
}

public class LinuxAdvertisingSlotTests
{
    private static LinuxAdvertisingSlot Slot(ScriptedTransport transport, AdvertisingInstancePool? pool = null, int intervalMs = 0)
        => new(transport, pool ?? new AdvertisingInstancePool(), NullLogger.Instance, intervalMs);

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
        slot.LastFailure.Should().Be("failed");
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
        slot.LastFailure.Should().Be(MgmtProtocol.StatusText(status));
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
        slot.LastFailure.Should().Be(nameof(TimeoutException));
        lost.Should().Be(0);
        transport.FailSets = null;
        (await slot.UpdateAsync(0xF0FF, [3])).Should().BeTrue("the next call works again");
    }

    [Fact]
    public async Task TheConfiguredIntervalOverridesTheRequestedClass()
    {
        var transport = new ScriptedTransport();
        using var slot = Slot(transport, intervalMs: 250);

        await slot.StartAsync(AdvertisingInterval.Min, TxPowerLevel.High, 0xF0FF, [1]);

        transport.Intervals.Should().Equal(AdvertisingInterval.Medium);
        slot.CallbackInfo!.StartedType.Should().Be("NonConnectable");
        slot.CallbackInfo.StartedIntervalMs.Should().Be(250);
    }

    [Theory]
    [InlineData(10, AdvertisingInterval.Min)]
    [InlineData(120, AdvertisingInterval.Low)]
    [InlineData(600, AdvertisingInterval.Medium)]
    [InlineData(900, AdvertisingInterval.High)]
    public void NearestClassMapsMillisecondsToTheClosestKnownInterval(int ms, AdvertisingInterval expected)
        => LinuxAdvertisingSlot.NearestClass(ms).Should().Be(expected);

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
        service.AdvertisingShaperDiagnostics.GetSnapshot().Settings.MaxSets.Should().Be(3);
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
        service.AdvertisingShaperDiagnostics.GetSnapshot().Sets.Should().BeLessThanOrEqualTo(1);
        foreach (var stream in streams)
        {
            stream.Dispose();
        }
    }
}
