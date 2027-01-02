using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.Vengit;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement;

/// <summary>
/// Tests of Device.SetOutputs for the GATT devices that keep their output values in OutputValuesGroup instances
/// (BuWizz, BuWizz 2, SBrick Light, Technic Move). Their output loops run on a BLE connection, which is not
/// available in tests, so the private groups are inspected by reflection.
/// </summary>
public sealed class GroupDeviceSetOutputsTests
{
    private const string DeviceAddress = "00:11:22:33:44:55";

    /// <summary>
    /// Calls a hook before every SetOutput, so a test can pause the writer in the middle of a batch.
    /// </summary>
    private sealed class Probe
    {
        private int _calls;

        public ManualResetEventSlim MidBatch { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        /// <summary>
        /// Blocks at the second SetOutput call until released.
        /// </summary>
        public void OnSetOutput()
        {
            if (Interlocked.Increment(ref _calls) == 2)
            {
                MidBatch.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
        }
    }

    private sealed class ProbedBuWizz(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : BuWizzDevice("BuWizz", DeviceAddress, [], repository, ble)
    {
        public override void SetOutput(int channel, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channel, value);
        }
    }

    private sealed class ProbedBuWizz2(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : BuWizz2Device("BuWizz2", DeviceAddress, [], [], repository, ble)
    {
        public override void SetOutput(int channel, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channel, value);
        }
    }

    private sealed class ProbedSBrickLight(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : SBrickLightDevice("SBrickLight", DeviceAddress, [], [], repository, ble)
    {
        public override void SetOutput(int channel, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channel, value);
        }
    }

    private sealed class ProbedTechnicMove(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : TechnicMoveDevice("TechnicMove", DeviceAddress, [], repository, ble)
    {
        public override void SetOutput(int channel, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channel, value);
        }
    }

    /// <summary>
    /// The device types under test.
    /// </summary>
    public static TheoryData<string> DeviceKinds => ["BuWizz", "BuWizz2", "SBrickLight", "TechnicMove"];

    /// <summary>
    /// The output group fields (whose lock a batch must hold) per device type.
    /// </summary>
    private static string[] GroupFields(string kind) => kind switch
    {
        "SBrickLight" => ["_bankOutputs0", "_bankOutputs1"],
        "TechnicMove" => ["_playVmValues", "_outputValues"],
        _ => ["_outputGroup"]
    };

    /// <summary>
    /// The group fields whose lock must be held in the middle of a batch (the ones the output loop reads as one unit).
    /// </summary>
    private static string[] LockedGroupFields(string kind) => kind == "TechnicMove" ? ["_playVmValues"] : GroupFields(kind);

    /// <summary>
    /// A batch with several channels (and, for Technic Move, the virtual PLAYVM drive channel).
    /// </summary>
    private static ChannelOutput[] BatchFor(string kind)
        => kind == "TechnicMove"
            ? [new(TechnicMoveDevice.CHANNEL_VM, 0.5f), new(0, 1f), new(1, -1f), new(2, 0.5f)]
            : [new(0, 1f), new(1, -1f), new(2, 0.5f), new(0, -0.5f)];

    [Theory]
    [MemberData(nameof(DeviceKinds))]
    public void SetOutputs_GivesSameValuesAsSetOutput(string kind)
    {
        var batch = BatchFor(kind);
        var single = Create(kind, null);
        foreach (var o in batch) { single.SetOutput(o.Channel, o.Value); }

        var batched = Create(kind, null);
        batched.SetOutputs(batch);

        PendingValues(batched, kind).Should().Equal(PendingValues(single, kind));
        PendingValues(batched, kind).Should().Contain(v => !IsZero(v));
    }

    [Theory]
    [InlineData("BuWizz")]
    [InlineData("BuWizz2")]
    public void SetOutputs_IllegalChannel_ThrowsAndAppliesNothing(string kind)
    {
        var device = Create(kind, null);

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        PendingValues(device, kind).Should().OnlyContain(v => IsZero(v));
    }

    [Theory]
    [MemberData(nameof(DeviceKinds))]
    public void SetOutputs_HoldsGroupLockWhileBatchIsInProgress(string kind)
    {
        var probe = new Probe();
        var device = Create(kind, probe);
        var batch = BatchFor(kind);
        var locks = LockedGroupFields(kind).Select(f => SyncRootOf(Group(device, f))).ToArray();

        var writerTask = Task.Run(() => device.SetOutputs(batch));
        probe.MidBatch.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the batch must reach its second channel");

        // the output loop takes these locks to snapshot the values, so it cannot see the half applied batch
        foreach (var syncRoot in locks)
        {
            Task.Run(() => TryEnterAndExit(syncRoot)).Result.Should().BeFalse("the batch must hold the lock until it is complete");
        }

        probe.Release.Set();
        writerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        foreach (var syncRoot in locks)
        {
            Task.Run(() => TryEnterAndExit(syncRoot)).Result.Should().BeTrue();
        }
    }

    private static Device Create(string kind, Probe? probe)
    {
        var repository = Mock.Of<IDeviceRepository>();
        var ble = Mock.Of<IBluetoothLEService>();
        return kind switch
        {
            "BuWizz" => new ProbedBuWizz(probe, repository, ble),
            "BuWizz2" => new ProbedBuWizz2(probe, repository, ble),
            "SBrickLight" => new ProbedSBrickLight(probe, repository, ble),
            _ => new ProbedTechnicMove(probe, repository, ble)
        };
    }

    /// <summary>
    /// Reads a private OutputValuesGroup field of the device (declared in the device class).
    /// </summary>
    private static object Group(Device device, string fieldName)
        => device.GetType().BaseType!.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(device)!;

    /// <summary>
    /// The lock of an OutputValuesGroup.
    /// </summary>
    private static Lock SyncRootOf(object group) => (Lock)group.GetType().GetProperty("SyncRoot")!.GetValue(group)!;

    /// <summary>
    /// The values set so far (not yet applied) of all groups of the device.
    /// </summary>
    private static object[] PendingValues(Device device, string kind)
        => GroupFields(kind)
            .SelectMany(f =>
            {
                var group = Group(device, f);
                var values = group.GetType().GetField("_outputValues", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(group)!;
                return ((IEnumerable)values).Cast<object>();
            })
            .ToArray();

    /// <summary>
    /// Whether a group value (int, byte or Half) is zero.
    /// </summary>
    private static bool IsZero(object value) => Convert.ToSingle(value is Half half ? (float)half : value) == 0f;

    /// <summary>
    /// Tries to take the lock from the calling thread without waiting.
    /// </summary>
    private static bool TryEnterAndExit(Lock syncRoot)
    {
        if (!syncRoot.TryEnter())
        {
            return false;
        }
        syncRoot.Exit();
        return true;
    }
}
