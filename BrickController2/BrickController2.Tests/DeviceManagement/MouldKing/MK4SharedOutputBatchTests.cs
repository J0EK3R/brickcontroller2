using BrickController2.BusinessLogic;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Tests that an OutputBatch driving several MK4 instances, which share one telegram, is sent as one telegram.
/// </summary>
[Collection(typeof(MK4SharedTelegramCollection))]
public sealed class MK4SharedOutputBatchTests : MouldKingDatagramTestsBase
{
    /// <summary>
    /// MK4 that pauses the writer when SetOutputs of this device validates its first channel, which is before it takes
    /// its own lock: the batch of a device set before is complete then.
    /// </summary>
    private sealed class ProbedMK4(string name, string address, IDeviceRepository repository, IBluetoothLEService ble, IMKPlatformService platform, IMouldKingDeviceManager manager, ProbeState? probe)
        : MK4(name, address, repository, ble, platform, manager)
    {
        public override int NumberOfChannels
        {
            get
            {
                probe?.OnFirstAccess();
                return base.NumberOfChannels;
            }
        }
    }

    private sealed class ProbeState
    {
        private int _armed;

        public ManualResetEventSlim Paused { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        /// <summary>
        /// Pauses at the next access, not at the ones of the device constructors.
        /// </summary>
        public void Arm() => _armed = 1;

        public void OnFirstAccess()
        {
            if (Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                Paused.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
        }
    }

    private MK4 Create(string address, ProbeState? probe = null)
        => new ProbedMK4("MK4", address, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object, probe);

    [Fact]
    public void SharedOutputLock_OfAllInstances_IsTheSameObject()
    {
        var device1 = Create(MK4.Device1);
        var device2 = Create(MK4.Device2);

        device1.SharedOutputLock.Should().NotBeNull();
        device1.SharedOutputLock.Should().BeSameAs(device2.SharedOutputLock);
    }

    [Fact]
    public void Apply_TwoMK4Instances_GivesSamePayloadAsSetOutputs()
    {
        var expectedDevice1 = Create(MK4.Device1);
        var expectedDevice2 = Create(MK4.Device2);
        expectedDevice1.SetOutputs([new(0, 1f), new(1, -1f)]);
        expectedDevice2.SetOutputs([new(2, 0.5f)]);
        expectedDevice1.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var device1 = Create(MK4.Device1);
        var device2 = Create(MK4.Device2);
        var batch = new OutputBatch();
        batch.Add(device1, 0, 1f);
        batch.Add(device2, 2, 0.5f);
        batch.Add(device1, 1, -1f);
        batch.Apply();

        device1.TryGetTelegram(false, out var payload).Should().BeTrue();
        payload.Should().Equal(expected);
    }

    [Fact]
    public void Apply_TwoMK4Instances_TelegramCannotBeReadBetweenTheTwoBatches()
    {
        var expectedDevice1 = Create(MK4.Device1);
        var expectedDevice2 = Create(MK4.Device2);
        expectedDevice1.SetOutputs([new(0, 1f), new(1, -1f)]);
        expectedDevice2.SetOutputs([new(2, 0.5f), new(3, -0.5f)]);
        expectedDevice1.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var probe = new ProbeState();
        var device1 = Create(MK4.Device1);
        var device2 = Create(MK4.Device2, probe);
        var reader = Create(MK4.Device3);
        var batch = new OutputBatch();
        batch.Add(device1, 0, 1f);
        batch.Add(device1, 1, -1f);
        batch.Add(device2, 2, 0.5f);
        batch.Add(device2, 3, -0.5f);

        probe.Arm();
        var writerTask = Task.Run(batch.Apply);
        probe.Paused.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the batch of the first device is complete and the second one has not been set yet");

        // a reader started now would return the telegram with the first device only unless it waits for the whole batch
        var readerTask = Task.Run(() => { reader.TryGetTelegram(false, out var p); return (byte[])p.Clone(); });
        readerTask.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the reader must wait until all devices are set");

        probe.Release.Set();
        writerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Result.Should().Equal(expected);
    }
}
