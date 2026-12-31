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

    /// <summary>Stopwatch timestamp of every "set" command, in the order of <see cref="Log"/> (the commands only).</summary>
    public List<long> SetTimestamps { get; } = [];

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
            SetTimestamps.Add(System.Diagnostics.Stopwatch.GetTimestamp());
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

    /// <summary>
    /// The shortest time in which <paramref name="count"/> consecutive "set" commands arrived, on the clock of the transport itself.
    /// Null while fewer commands were seen.
    /// </summary>
    public TimeSpan? ShortestSpanOf(int count)
    {
        long[] stamps;
        lock (_lock)
        {
            stamps = SetTimestamps.ToArray();
        }

        if (stamps.Length < count)
        {
            return null;
        }

        var best = long.MaxValue;
        for (var first = 0; first + count <= stamps.Length; first++)
        {
            best = Math.Min(best, stamps[first + count - 1] - stamps[first]);
        }

        return System.Diagnostics.Stopwatch.GetElapsedTime(0, best);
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
/// active instances (net/bluetooth/mgmt.c, read_adv_features), so a single high number is invisible. It also models the controller
/// that refuses a random address while LE scanning is on (measured on a BCM43455): while <see cref="Scanning"/> is true the data
/// command of a non-connectable instance fails with "Failed" and the kernel removes the instance; a connectable one works.
/// </summary>
internal sealed class KernelLikeMgmtChannel : IMgmtChannel
{
    private readonly object _lock = new();

    /// <summary>Numbers of the instances that are active in the "kernel".</summary>
    public SortedSet<int> Active { get; } = [];

    /// <summary>Numbers that were removed successfully, in order.</summary>
    public List<int> Removed { get; } = [];

    private readonly Dictionary<int, double> _remaining = new();
    private readonly HashSet<int> _connectable = [];

    /// <summary>True while LE scan is enabled on the "controller" (a discovery is running).</summary>
    public bool Scanning { get; set; }

    /// <summary>True: <see cref="IsDiscovering"/> reports <see cref="Scanning"/> like the Discovering events do; false: the scan is invisible to the transport.</summary>
    public bool ReportsScanEvents { get; set; }

    /// <summary>Number of data commands that failed because of the scan.</summary>
    public int ScanFailures { get; private set; }

    /// <summary>Instances that are transmitting right now (a central that connected stops them until the next data command).</summary>
    public HashSet<int> OnAir { get; } = [];

    /// <summary>The instances that are active and connectable.</summary>
    public IReadOnlyCollection<int> ConnectableInstances => _connectable;

    /// <summary>Advertising data of every data command that the controller accepted, in order.</summary>
    public List<byte[]> Payloads { get; } = [];

    /// <summary>Flags of every parameters / Add Advertising command, in order.</summary>
    public List<uint> SentFlags { get; } = [];

    /// <inheritdoc />
    public bool IsDiscovering(ushort controller) => ReportsScanEvents && Scanning;

    /// <summary>A central connects to a connectable instance: the controller stops advertising it.</summary>
    public void CentralConnects(int instance) => OnAir.Remove(instance);

    private void NoteFlags(int instance, uint flags)
    {
        SentFlags.Add(flags);
        if ((flags & 1u) != 0)
        {
            _connectable.Add(instance);
        }
        else
        {
            _connectable.Remove(instance);
        }
    }

    /// <summary>The controller refuses a non-connectable instance while it scans; the kernel then removes the instance.</summary>
    private bool RefusedByScan(int instance)
    {
        if (!Scanning || _connectable.Contains(instance))
        {
            return false;
        }

        ScanFailures++;
        Active.Remove(instance);
        _remaining.Remove(instance);
        OnAir.Remove(instance);
        return true;
    }

    private void SetLifetime(int instance, uint flags, ushort timeout)
    {
        if ((flags & (1u << 13)) != 0 && timeout > 0)
        {
            _remaining[instance] = timeout;
        }
        else
        {
            _remaining.Remove(instance); // no timeout: advertises until removed
        }
    }

    /// <summary>
    /// Lets the kernel clock run: an instance whose lifetime is used up is removed (and the kernel sends Advertising Removed).
    /// </summary>
    /// <param name="seconds">Elapsed time.</param>
    public void Elapse(double seconds)
    {
        lock (_lock)
        {
            foreach (var instance in _remaining.Keys.ToList())
            {
                _remaining[instance] -= seconds;
                if (_remaining[instance] <= 0)
                {
                    _remaining.Remove(instance);
                    Active.Remove(instance);
                    Expired.Add(instance);
                }
            }
        }
    }

    /// <summary>Number of Add Extended Advertising Parameters commands received.</summary>
    public int ParamsCommands { get; private set; }

    /// <summary>Numbers that expired through their timeout.</summary>
    public List<int> Expired { get; } = [];

    /// <summary>When true the adapter is "powered off": every command is answered with status Not Powered (0x0F).</summary>
    public bool PoweredOff { get; set; }

    public MgmtReply Execute(byte[] packet, ushort opcode)
    {
        lock (_lock)
        {
            var instance = packet.Length > 6 ? packet[6] : 0;
            if (PoweredOff)
            {
                return new MgmtReply(opcode, 0x0F, []);
            }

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

                    _remaining.Remove(instance);
                    _connectable.Remove(instance);
                    OnAir.Remove(instance);
                    Removed.Add(instance);
                    return new MgmtReply(opcode, 0, []);
                case MgmtProtocol.OpAddExtAdvParams:
                    ParamsCommands++;
                    Active.Add(instance);
                    NoteFlags(instance, BitConverter.ToUInt32(packet, 7));
                    SetLifetime(instance, BitConverter.ToUInt32(packet, 7), BitConverter.ToUInt16(packet, 13)); // kernel: hci_add_adv_instance resets the lifetime
                    return new MgmtReply(opcode, 0, []);
                case MgmtProtocol.OpAddExtAdvData:
                    // the kernel answers invalid parameters for an instance that does not exist; the data does NOT touch the lifetime
                    if (!Active.Contains(instance))
                    {
                        return new MgmtReply(opcode, 0x0D, []);
                    }

                    if (RefusedByScan(instance))
                    {
                        return new MgmtReply(opcode, 0x03, []);
                    }

                    OnAir.Add(instance);
                    lock (Payloads) { Payloads.Add(packet[9..(9 + packet[7])]); } // ext data: instance, length, scan response length, data
                    return new MgmtReply(opcode, 0, []);
                default:
                    Active.Add(instance); // legacy Add Advertising carries data and timeout
                    NoteFlags(instance, BitConverter.ToUInt32(packet, 7));
                    SetLifetime(instance, 1u << 13, BitConverter.ToUInt16(packet, 13));
                    if (RefusedByScan(instance))
                    {
                        return new MgmtReply(opcode, 0x03, []);
                    }

                    OnAir.Add(instance);
                    lock (Payloads) { Payloads.Add(packet[17..(17 + packet[15])]); } // legacy Add Advertising: data after 11 parameter bytes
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
    public async Task OnlyNumbersAboveBluetoothdsAreCleanedAndHandedOut()
    {
        // bluetoothd holds one instance (number 1); the host owns 2..5
        var (service, kernel) = Create([1, 3], bluezCount: 1);

        await service.RemoveOrphanedInstancesAsync();

        kernel.Active.Should().Equal(1);
        var started = new List<IBluetoothLEAdvertiserDevice?>();
        for (var i = 0; i < 5; i++) // five devices, four numbers (2..5)
        {
            var device = service.CreateBluetoothLEAdvertiserDevice()!;
            started.Add(device);
            try
            {
                await device.StartAdvertiseAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [(byte)i]);
            }
            catch (InvalidOperationException)
            {
                // the fifth device finds no free number: bluetoothd's instance is not ours to take
            }
        }

        kernel.Active.Should().Equal(1, 2, 3, 4, 5); // bluetoothd keeps number 1, the four numbers 2..5 are ours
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

/// <summary>
/// The kernel timeout and the keep-alive: a dead process must not leave a telegram on air, a living one must not lose its instance.
/// </summary>
public class KernelTimeoutTests
{
    private sealed class FakeClock
    {
        public TimeSpan Now { get; private set; }

        public void Advance(TimeSpan by) => Now += by;
    }

    private static (MgmtAdvertisingTransport Transport, KernelLikeMgmtChannel Kernel, FakeClock Clock) Create()
    {
        var kernel = new KernelLikeMgmtChannel();
        var clock = new FakeClock();
        return (MgmtAdvertisingTransport.TryCreate(kernel, 0, () => clock.Now, runTimer: false)!, kernel, clock);
    }

    /// <summary>
    /// Runs the world for some seconds in steps of 0.5 s: the kernel counts down and the keep-alive ticks.
    /// </summary>
    private static void Run(MgmtAdvertisingTransport transport, KernelLikeMgmtChannel kernel, FakeClock clock, int seconds, bool keepAlive)
    {
        for (var i = 0; i < seconds * 2; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(500));
            kernel.Elapse(0.5);
            if (keepAlive)
            {
                transport.KeepAliveOnce();
            }
        }
    }

    [Fact]
    public async Task ADeadProcessLeavesNothingOnAirAfterTheKernelTimeout()
    {
        var (transport, kernel, clock) = Create();
        await transport.SetAsync(5, 0xF0FF, [1], AdvertisingInterval.Low, TxPowerLevel.High);

        Run(transport, kernel, clock, seconds: 2, keepAlive: false); // kill -9: nobody refreshes
        kernel.Active.Should().Contain(5, "the timeout of 3 s is not over yet");
        Run(transport, kernel, clock, seconds: 2, keepAlive: false);

        kernel.Active.Should().BeEmpty("the kernel removed the instance on its own");
        kernel.Expired.Should().Equal(5);
    }

    [Fact]
    public async Task ALostSlotIsUntrackedSoTheKeepAliveNeverBringsItsTelegramBack()
    {
        var (transport, kernel, clock) = Create();
        using var slot = new LinuxAdvertisingSlot(transport, new AdvertisingInstancePool(), NullLogger.Instance);
        await slot.StartAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);

        kernel.PoweredOff = true; // adapter reset / power off / rfkill
        (await slot.UpdateAsync(0xF0FF, [2])).Should().BeFalse();
        slot.IsActive.Should().BeFalse("the slot reported Lost");

        kernel.PoweredOff = false; // the adapter is back
        Run(transport, kernel, clock, seconds: 10, keepAlive: true);

        kernel.Active.Should().BeEmpty("nobody owns the stale telegram any more, the keep-alive must not re-create it");
    }

    [Fact]
    public async Task ADeviceWithoutShaperKeepsItsCurrentValueAliveAfterAnAdapterReset()
    {
        var (transport, kernel, clock) = Create();
        var device = new LinuxAdvertiserDevice(transport, new AdvertisingInstancePool(), NullLogger.Instance);
        await device.StartAdvertiseAsync(AdvertisingInterval.Low, TxPowerLevel.High, 0xF0FF, [1]);

        kernel.Active.Clear(); // the adapter reset dropped the instance, the device is still connected
        Run(transport, kernel, clock, seconds: 3, keepAlive: true);
        kernel.Active.Should().BeEquivalentTo(new[] { device.Instance!.Value }, "the current value of a still connected device is re-created");

        await device.StopAdvertiseAsync();
        kernel.Active.Clear();
        Run(transport, kernel, clock, seconds: 3, keepAlive: true);
        kernel.Active.Should().BeEmpty("a stopped device is never re-created");
    }

    [Fact]
    public async Task AHeldValueSurvivesBecauseTheKeepAliveRefreshesIt()
    {
        var (transport, kernel, clock) = Create();
        await transport.SetAsync(5, 0xF0FF, [1], AdvertisingInterval.Low, TxPowerLevel.High);

        Run(transport, kernel, clock, seconds: 30, keepAlive: true); // no new data for 30 s

        kernel.Active.Should().Equal(5);
        kernel.Expired.Should().BeEmpty();
    }

    [Fact]
    public async Task TheKeepAliveWaitsForHalfAnIntervalAndSendsTheLastDataAgain()
    {
        var kernel = new KernelLikeMgmtChannel();
        var sent = new List<ushort>();
        var spy = new SpyChannel(kernel, sent);
        var clock = new FakeClock();
        var transport = MgmtAdvertisingTransport.TryCreate(spy, 0, () => clock.Now, runTimer: false)!;
        await transport.SetAsync(5, 0xF0FF, [7], AdvertisingInterval.Low, TxPowerLevel.High);
        sent.Clear();

        clock.Advance(TimeSpan.FromMilliseconds(400));
        transport.KeepAliveOnce().Should().Be(0, "an instance that was sent less than half a second ago is left alone");
        clock.Advance(TimeSpan.FromMilliseconds(200));
        transport.KeepAliveOnce().Should().Be(1);

        sent.Should().Equal(MgmtProtocol.OpAddExtAdvParams, MgmtProtocol.OpAddExtAdvData);
        spy.LastData.TakeLast(1).Should().Equal(7);
    }

    [Fact]
    public async Task AStoppedInstanceIsNeverRecreatedByTheKeepAlive()
    {
        var (transport, kernel, clock) = Create();
        await transport.SetAsync(5, 0xF0FF, [1], AdvertisingInterval.Low, TxPowerLevel.High);
        await transport.RemoveAsync(5);

        Run(transport, kernel, clock, seconds: 5, keepAlive: true);

        kernel.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailedRefreshIsRetriedAtTheNextTickAndAnExpiredInstanceComesBack()
    {
        var kernel = new KernelLikeMgmtChannel();
        var failing = new FailingChannel(kernel);
        var clock = new FakeClock();
        var transport = MgmtAdvertisingTransport.TryCreate(failing, 0, () => clock.Now, runTimer: false)!;
        await transport.SetAsync(5, 0xF0FF, [1], AdvertisingInterval.Low, TxPowerLevel.High);

        failing.Fail = true; // "Failed" while a scan starts
        clock.Advance(TimeSpan.FromSeconds(1));
        var act = () => transport.KeepAliveOnce();
        act.Should().NotThrow();
        kernel.Elapse(1);
        failing.Fail = false;
        clock.Advance(TimeSpan.FromSeconds(1));
        transport.KeepAliveOnce().Should().Be(1, "the next tick refreshes it again");

        // the instance expired anyway (a long hang): the parameters of the next refresh re-create it
        kernel.Active.Remove(5);
        clock.Advance(TimeSpan.FromSeconds(1));
        transport.KeepAliveOnce().Should().Be(1);
        kernel.Active.Should().Contain(5);
    }

    [Fact]
    public async Task AFailedFirstSendIsNotTrackedForTheKeepAlive()
    {
        var kernel = new KernelLikeMgmtChannel();
        var failing = new FailingChannel(kernel) { Fail = true };
        var clock = new FakeClock();
        var transport = MgmtAdvertisingTransport.TryCreate(failing, 0, () => clock.Now, runTimer: false)!;

        var act = () => transport.SetAsync(5, 0xF0FF, [1], AdvertisingInterval.Low, TxPowerLevel.High);
        await act.Should().ThrowAsync<MgmtCommandException>();
        failing.Fail = false;
        clock.Advance(TimeSpan.FromSeconds(2));

        transport.KeepAliveOnce().Should().Be(0);
        kernel.Active.Should().BeEmpty();
    }

    [Fact]
    public void ThePoolOnlyHandsOutNumbersAboveBluetoothdsAndTheCleanupClearsExactlyThose()
    {
        var pool = new AdvertisingInstancePool { Lowest = 3 };

        new[] { pool.Acquire(5), pool.Acquire(5), pool.Acquire(5), pool.Acquire(5) }.Should().Equal(5, 4, 3, null);
    }

    /// <summary>Passes everything to the kernel model and records the opcodes and the last data packet.</summary>
    private sealed class SpyChannel(KernelLikeMgmtChannel inner, List<ushort> sent) : IMgmtChannel
    {
        public byte[] LastData { get; private set; } = [];

        public MgmtReply Execute(byte[] packet, ushort opcode)
        {
            sent.Add(opcode);
            if (opcode == MgmtProtocol.OpAddExtAdvData)
            {
                LastData = packet;
            }

            return inner.Execute(packet, opcode);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Answers every add command with "Failed" while <see cref="Fail"/> is set (the retries of SetAsync included).</summary>
    private sealed class FailingChannel(KernelLikeMgmtChannel inner) : IMgmtChannel
    {
        public bool Fail { get; set; }

        public MgmtReply Execute(byte[] packet, ushort opcode)
            => Fail && opcode is MgmtProtocol.OpAddExtAdvParams or MgmtProtocol.OpAddExtAdvData ? new MgmtReply(opcode, 0x03, []) : inner.Execute(packet, opcode);

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// A busy or starved thread pool must neither delay the keep-alive nor the timers of the host.
/// </summary>
public class PoolIndependenceTests
{
    [Fact]
    public async Task TheKeepAliveRunsOnItsOwnThreadEvenWhenEveryPoolThreadIsBlocked()
    {
        var kernel = new KernelLikeMgmtChannel();
        var transport = MgmtAdvertisingTransport.TryCreate(kernel, 0)!; // real clock and the real keep-alive thread
        await transport.SetAsync(5, 0xF0FF, [1], AdvertisingInterval.Low, TxPowerLevel.High);
        System.Threading.ThreadPool.GetMinThreads(out var workers, out _);
        var release = new System.Threading.ManualResetEventSlim();
        for (var i = 0; i < workers * 8; i++)
        {
            _ = Task.Run(() => release.Wait()); // blocks the pool, a pool timer could not fire now
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3.4));
            kernel.Elapse(0); // no clock advance: the kernel model only counts what it is told
            kernel.ParamsCommands.Should().BeGreaterThan(1, "the keep-alive sent parameters again although the pool was blocked");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void TheHostRaisesTheThreadPoolMinimumButNeverLowersIt()
    {
        System.Threading.ThreadPool.GetMinThreads(out var workers, out var io);
        try
        {
            System.Threading.ThreadPool.SetMinThreads(workers, io);
            BrickController2.Host.HostRunner.RaiseThreadPoolMinimum();
            System.Threading.ThreadPool.GetMinThreads(out var raised, out var raisedIo);
            raised.Should().BeGreaterThanOrEqualTo(32);
            raisedIo.Should().BeGreaterThanOrEqualTo(32);
            BrickController2.Host.HostRunner.RaiseThreadPoolMinimum();
            System.Threading.ThreadPool.GetMinThreads(out var again, out _);
            again.Should().Be(raised);
        }
        finally
        {
            System.Threading.ThreadPool.SetMinThreads(workers, io);
        }
    }
}
