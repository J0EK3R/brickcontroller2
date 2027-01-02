using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Settings;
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
/// Tests of Device.SetOutputs for the GATT devices that keep their output values behind their own output lock
/// (BuWizz 3, Circuit Cube, SBrick, MK DIY). Their output loops run on a BLE connection, which is not available in
/// tests, so the private output values and the private lock are inspected by reflection.
/// </summary>
public sealed class GattDeviceSetOutputsTests
{
    private static readonly ChannelOutput[] Batch = [new(0, 1f), new(1, -1f), new(2, 0.5f), new(0, -0.5f)];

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

    private sealed class ProbedBuWizz3(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : BuWizz3Device("BuWizz3", "00:11:22:33:44:55", [], repository, ble)
    {
        public override void SetOutput(int channel, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channel, value);
        }
    }

    private sealed class ProbedCircuitCube(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : CircuitCubeDevice("CircuitCube", "00:11:22:33:44:55", repository, ble)
    {
        public override void SetOutput(int channel, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channel, value);
        }
    }

    private sealed class ProbedSBrick(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : SBrickDevice("SBrick", "00:11:22:33:44:55", repository, ble)
    {
        public override void SetOutput(int channel, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channel, value);
        }
    }

    private sealed class ProbedMKDiy(Probe? probe, IDeviceRepository repository, IBluetoothLEService ble)
        : MK_DIY("MK DIY", "00:11:22:33:44:55", repository, ble)
    {
        public override void SetOutput(int channelNo, float value)
        {
            probe?.OnSetOutput();
            base.SetOutput(channelNo, value);
        }
    }

    /// <summary>
    /// The device types under test, created with an optional probe.
    /// </summary>
    public static TheoryData<string> DeviceKinds => ["BuWizz3", "CircuitCube", "SBrick", "MK_DIY"];

    [Theory]
    [MemberData(nameof(DeviceKinds))]
    public void SetOutputs_GivesSameValuesAsSetOutput(string kind)
    {
        var single = Create(kind, null);
        foreach (var o in Batch) { single.SetOutput(o.Channel, o.Value); }

        var batched = Create(kind, null);
        batched.SetOutputs(Batch);

        OutputValues(batched).Should().Equal(OutputValues(single));
        OutputValues(batched).Should().Contain(v => Convert.ToInt32(v) != 0);
    }

    [Theory]
    [MemberData(nameof(DeviceKinds))]
    public void SetOutputs_IllegalChannel_ThrowsAndAppliesNothing(string kind)
    {
        var device = Create(kind, null);

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        OutputValues(device).Should().OnlyContain(v => Convert.ToInt32(v) == 0);
    }

    [Theory]
    [MemberData(nameof(DeviceKinds))]
    public void SetOutputs_HoldsOutputLockWhileBatchIsInProgress(string kind)
    {
        var probe = new Probe();
        var device = Create(kind, probe);
        var outputLock = device.GetType().BaseType!
            .GetField("_outputLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(device)!;

        var writerTask = Task.Run(() => device.SetOutputs(Batch));
        probe.MidBatch.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the batch must reach its second channel");

        // the output loop takes this lock to read the values, so it cannot see the half applied batch
        Task.Run(() => TryEnterAndExit(outputLock)).Result.Should().BeFalse("the batch must hold the lock until it is complete");

        probe.Release.Set();
        writerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        Task.Run(() => TryEnterAndExit(outputLock)).Result.Should().BeTrue();
    }

    private static Device Create(string kind, Probe? probe)
    {
        var repository = Mock.Of<IDeviceRepository>();
        var ble = Mock.Of<IBluetoothLEService>();
        return kind switch
        {
            "BuWizz3" => new ProbedBuWizz3(probe, repository, ble),
            "CircuitCube" => new ProbedCircuitCube(probe, repository, ble),
            "SBrick" => new ProbedSBrick(probe, repository, ble),
            _ => new ProbedMKDiy(probe, repository, ble)
        };
    }

    /// <summary>
    /// Reads the private output values of the device (the array declared in the device class).
    /// </summary>
    private static object[] OutputValues(Device device)
    {
        var field = device.GetType().BaseType!.GetField("_outputValues", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((IEnumerable)field.GetValue(device)!).Cast<object>().ToArray();
    }

    /// <summary>
    /// Tries to take the lock from the calling thread without waiting.
    /// </summary>
    private static bool TryEnterAndExit(object lockObject)
    {
        if (!Monitor.TryEnter(lockObject))
        {
            return false;
        }
        Monitor.Exit(lockObject);
        return true;
    }
}
