// Tests of the advertising safety net: no instance stays in the kernel after the process (orphan cleanup by number, orderly
// shutdown), no data update re-creates a stopped instance, and the transport forgets its parameter cache after a failure.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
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

/// <summary>
/// Management channel that behaves like the kernel: it keeps the set of active instances, answers Remove Advertising for an
/// instance that is not there with "invalid parameters" and lists only the instances whose number is not above the number of
/// active instances (net/bluetooth/mgmt.c, read_adv_features), so a single high number is invisible.
/// </summary>
internal sealed class KernelLikeMgmtChannel : IMgmtChannel
{
    private readonly object _lock = new();

    /// <summary>Numbers of the instances that are active in the "kernel".</summary>
    public SortedSet<int> Active { get; } = [];

    /// <summary>Numbers that were removed successfully, in order.</summary>
    public List<int> Removed { get; } = [];

    public MgmtReply Execute(byte[] packet, ushort opcode)
    {
        lock (_lock)
        {
            var instance = packet.Length > 6 ? packet[6] : 0;
            switch (opcode)
            {
                case MgmtProtocol.OpReadAdvertisingFeatures:
                    var visible = Active.Where(i => i <= Active.Count).Select(i => (byte)i).ToArray();
                    return new MgmtReply(opcode, 0, [0xFF, 0x7F, 0x00, 0x00, 31, 31, 5, (byte)visible.Length, .. visible]);
                case MgmtProtocol.OpRemoveAdvertising:
                    if (!Active.Remove(instance))
                    {
                        return new MgmtReply(opcode, 0x0D, []);
                    }

                    Removed.Add(instance);
                    return new MgmtReply(opcode, 0, []);
                default:
                    Active.Add(instance); // Add Advertising / Add Extended Advertising Parameters / Data
                    return new MgmtReply(opcode, 0, []);
            }
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Advertising instances live in the kernel and outlive the process: they are removed at start (orphans) and at stop.
/// </summary>
public class OrphanedInstanceTests
{
    private static (LinuxBluetoothLEService Service, KernelLikeMgmtChannel Kernel) Create(int[] active, int? bluezCount)
    {
        var kernel = new KernelLikeMgmtChannel();
        foreach (var number in active)
        {
            kernel.Active.Add(number);
        }

        var transport = MgmtAdvertisingTransport.TryCreate(kernel, 0)!;
        var bluez = new FakeBlueZClient { BlueZActiveInstances = bluezCount };
        var service = new LinuxBluetoothLEService(bluez, "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport),
            NullLogger<LinuxBluetoothLEService>.Instance);
        return (service, kernel);
    }

    [Fact]
    public void TheFeatureReplyListsTheActiveInstances()
    {
        MgmtProtocol.ParseAdvertisingFeatures([0xFF, 0x7F, 0, 0, 31, 31, 5, 2, 2, 5])!.ActiveInstances.Should().Equal(2, 5);
        MgmtProtocol.ParseAdvertisingFeatures([0xFF, 0x7F, 0, 0, 31, 31, 5, 3, 1])!.ActiveInstances.Should().Equal(1); // cut, not read past the end
    }

    [Fact]
    public async Task ASingleHighInstanceIsInvisibleInTheListButIsRemoved()
    {
        // the measured case: instance 5 transmits, the kernel lists nothing
        var (service, kernel) = Create([5], bluezCount: 0);
        MgmtProtocol.ParseAdvertisingFeatures(kernel.Execute(MgmtProtocol.Command(MgmtProtocol.OpReadAdvertisingFeatures, 0, []), MgmtProtocol.OpReadAdvertisingFeatures).Parameters)!
            .ActiveInstances.Should().BeEmpty("the kernel hides it");

        var removed = await service.RemoveOrphanedInstancesAsync();

        removed.Should().Equal(5);
        kernel.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task TheLowestInstancesBelongToBluetoothdAndAreLeftAlone()
    {
        var (service, kernel) = Create([1, 4, 5], bluezCount: 1);

        await service.RemoveOrphanedInstancesAsync();

        kernel.Removed.Should().Equal(5, 4);
        kernel.Active.Should().Equal(1);
    }

    [Fact]
    public async Task WithoutTheBluetoothdCountTheTopNumbersAreStillCleared()
    {
        var (service, kernel) = Create([2, 5], bluezCount: null);

        await service.RemoveOrphanedInstancesAsync();

        kernel.Active.Should().Equal(2); // 5 (the motor) is gone, 2 (maybe bluetoothd) stays
    }

    [Fact]
    public async Task ABlueZTransportHasNothingToClean()
    {
        var bluez = new FakeBlueZClient();
        var service = new LinuxBluetoothLEService(bluez, "hci0", () => Task.FromResult<IAdvertisingTransport?>(new BlueZAdvertisingTransport(bluez)),
            NullLogger<LinuxBluetoothLEService>.Instance);

        (await service.RemoveOrphanedInstancesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ShutdownRemovesWhatThisProcessStarted()
    {
        var (service, kernel) = Create([], bluezCount: 0);
        var advertiser = service.CreateBluetoothLEAdvertiserDevice()!;
        await advertiser.StartAdvertiseAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);
        for (var i = 0; i < 50 && kernel.Active.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        kernel.Active.Should().NotBeEmpty("the instance of this process is on air");

        await service.ShutdownAdvertisingAsync();

        kernel.Active.Should().BeEmpty("no telegram stays on air when the process ends");
    }
}

/// <summary>
/// The hosted service that runs the cleanup at start and stop, and the unit file that restarts a crashed host.
/// </summary>
public class AdvertisingLifecycleTests
{
    private static BrickController2.Host.AdvertisingLifecycleService Lifecycle(LinuxBluetoothLEService? service)
    {
        var provider = new Moq.Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(LinuxBluetoothLEService))).Returns(service);
        var devices = new Moq.Mock<BrickController2.DeviceManagement.IDeviceManager>();
        devices.Setup(d => d.Devices).Returns([]);
        return new BrickController2.Host.AdvertisingLifecycleService(provider.Object, devices.Object, NullLogger<BrickController2.Host.AdvertisingLifecycleService>.Instance);
    }

    private static (LinuxBluetoothLEService Service, KernelLikeMgmtChannel Kernel) Orphaned()
    {
        // instance 5 (a motor telegram) is left over from a process that is gone
        var kernel = new KernelLikeMgmtChannel();
        kernel.Active.Add(5);
        var transport = MgmtAdvertisingTransport.TryCreate(kernel, 0)!;
        var service = new LinuxBluetoothLEService(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport),
            NullLogger<LinuxBluetoothLEService>.Instance);
        return (service, kernel);
    }

    [Fact]
    public async Task StartRemovesTheOrphansBeforeAnythingElseHappens()
    {
        var (service, kernel) = Orphaned();

        await Lifecycle(service).StartAsync(default);

        kernel.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task StopRemovesWhatIsLeftInTheKernel()
    {
        var (service, kernel) = Orphaned();

        await Lifecycle(service).StopAsync(default);

        kernel.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSimulationHasNothingToClean()
    {
        var lifecycle = Lifecycle(null);

        await lifecycle.StartAsync(default);
        await lifecycle.StopAsync(default);
    }

    [Fact]
    public void TheUnitRestartsACrashedHostQuicklyAndStopsItCleanly()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "packaging", "brickcontroller2.service")))
        {
            dir = dir.Parent;
        }

        var unit = System.IO.File.ReadAllText(System.IO.Path.Combine(dir!.FullName, "packaging", "brickcontroller2.service"));

        // SIGKILL counts as an unclean exit: on-failure restarts it after RestartSec and the start cleanup clears the orphans
        unit.Should().Contain("Restart=on-failure").And.Contain("RestartSec=3");
        unit.Should().NotContain("KillMode=none", "systemd must be able to SIGTERM the host so that it can clean up");
    }
}

public class AdvertisingRaceAndCacheTests
{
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

}
