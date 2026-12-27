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
/// Tests of Device.SetOutputs for the MouldKing devices: same payload as single SetOutput calls, argument checks,
/// and the telegram reader never seeing a half applied batch.
/// </summary>
[Collection(typeof(MK4SharedTelegramCollection))]
public sealed class MouldKingSetOutputsTests : MouldKingDatagramTestsBase
{
    /// <summary>
    /// Pauses the writer in the middle of a batch (while processing the second channel).
    /// </summary>
    private sealed class BatchProbe
    {
        private int _calls;

        public ManualResetEventSlim MidBatch { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        /// <summary>
        /// Called for every processed channel value; blocks at the second one until released.
        /// </summary>
        public void OnProcessChannelValue()
        {
            if (Interlocked.Increment(ref _calls) == 2)
            {
                MidBatch.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
        }
    }

    private sealed class ProbedMK4(string name, string address, IDeviceRepository repository, IBluetoothLEService ble, IMKPlatformService platform, IMouldKingDeviceManager manager)
        : MK4(name, address, repository, ble, platform, manager)
    {
        public BatchProbe? Probe { get; set; }

        protected override (byte value, bool flag) ProcessChannelValue(int channelNo, float value)
        {
            Probe?.OnProcessChannelValue();
            return base.ProcessChannelValue(channelNo, value);
        }
    }

    private sealed class ProbedMK5(string name, string address, IDeviceRepository repository, IBluetoothLEService ble, IMKPlatformService platform, IMouldKingDeviceManager manager)
        : MK5(name, address, repository, ble, platform, manager)
    {
        public BatchProbe? Probe { get; set; }

        protected override (byte value, bool flag) ProcessChannelValue(int channelNo, float value)
        {
            Probe?.OnProcessChannelValue();
            return base.ProcessChannelValue(channelNo, value);
        }
    }

    private sealed class ProbedMK6(string name, string address, IDeviceRepository repository, IBluetoothLEService ble, IMKPlatformService platform, IMouldKingDeviceManager manager)
        : MK6(name, address, repository, ble, platform, manager)
    {
        public BatchProbe? Probe { get; set; }

        protected override (byte value, bool flag) ProcessChannelValue(int channelNo, float value)
        {
            Probe?.OnProcessChannelValue();
            return base.ProcessChannelValue(channelNo, value);
        }
    }

    private static readonly ChannelOutput[] Batch = [new(0, 1f), new(1, -1f), new(2, 0.5f), new(3, -0.5f)];

    [Fact]
    public void MK4_SetOutputs_GivesSamePayloadAsSetOutput()
    {
        var single = CreateMK4(MK4.Device2);
        foreach (var o in Batch) { single.SetOutput(o.Channel, o.Value); }
        single.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var batched = CreateMK4(MK4.Device2);
        batched.SetOutputs(Batch);

        batched.TryGetTelegram(false, out var payload).Should().BeTrue();
        payload.Should().Equal(expected);
    }

    [Fact]
    public void MK5_SetOutputs_GivesSamePayloadAsSetOutput_IncludingVirtualChannel()
    {
        // channel 4 is the virtual turret lock channel
        ChannelOutput[] batch = [.. Batch, new(4, 1f)];
        var single = CreateMK5();
        foreach (var o in batch) { single.SetOutput(o.Channel, o.Value); }
        single.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var batched = CreateMK5();
        batched.SetOutputs(batch);

        batched.TryGetTelegram(false, out var payload).Should().BeTrue();
        payload.Should().Equal(expected);
    }

    [Fact]
    public void MK6_SetOutputs_GivesSamePayloadAsSetOutput()
    {
        var single = CreateMK6();
        foreach (var o in Batch) { single.SetOutput(o.Channel, o.Value); }
        single.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var batched = CreateMK6();
        batched.SetOutputs(Batch);

        batched.TryGetTelegram(false, out var payload).Should().BeTrue();
        payload.Should().Equal(expected);
    }

    [Fact]
    public void SetOutputs_LastValueOfSameChannelWins()
    {
        var device = CreateMK6();

        device.SetOutputs([new(0, 1f), new(0, -1f)]);

        device.TryGetTelegram(false, out var payload).Should().BeTrue();
        payload[3].Should().Be(0x00);
    }

    [Fact]
    public void MK4_SetOutputs_IllegalChannel_ThrowsAndAppliesNothing()
    {
        var device = CreateMK4(MK4.Device1);

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        device.TryGetTelegram(false, out var payload).Should().BeTrue();
        payload[3].Should().Be(0x88);
    }

    [Fact]
    public void MK5_SetOutputs_IllegalChannel_Throws()
    {
        var device = CreateMK5();

        Action action = () => device.SetOutputs([new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void MK6_SetOutputs_IllegalChannel_ThrowsAndAppliesNothing()
    {
        var device = CreateMK6();

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        device.TryGetTelegram(false, out var payload).Should().BeTrue();
        payload[3].Should().Be(0x80);
    }

    [Fact]
    public void MKBaseByte_TryGetTelegram_BlocksWhileBatchIsInProgress()
    {
        var expectedDevice = CreateMK6();
        expectedDevice.SetOutputs(Batch);
        expectedDevice.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var probe = new BatchProbe();
        var device = new ProbedMK6("MK6", MK6.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object) { Probe = probe };

        AssertReaderBlocksUntilBatchEnds(probe, () => device.SetOutputs(Batch), () => { device.TryGetTelegram(false, out var p); return p; }, expected);
    }

    [Fact]
    public void MKBaseNibble_TryGetTelegram_BlocksWhileBatchIsInProgress()
    {
        var expectedDevice = CreateMK5();
        expectedDevice.SetOutputs(Batch);
        expectedDevice.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var probe = new BatchProbe();
        var device = new ProbedMK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object) { Probe = probe };

        AssertReaderBlocksUntilBatchEnds(probe, () => device.SetOutputs(Batch), () => { device.TryGetTelegram(false, out var p); return p; }, expected);
    }

    [Fact]
    public void MK4_TryGetTelegram_OfAnotherInstance_BlocksWhileBatchIsInProgress()
    {
        // the three MK4 instances share one telegram, so a reader of instance 1 must wait for a batch of instance 2
        var expectedDevice = CreateMK4(MK4.Device2);
        expectedDevice.SetOutputs(Batch);
        expectedDevice.TryGetTelegram(false, out var expected);
        expected = (byte[])expected.Clone();

        var probe = new BatchProbe();
        var writer = new ProbedMK4("MK4", MK4.Device2, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        var reader = CreateMK4(MK4.Device1);
        writer.Probe = probe;

        AssertReaderBlocksUntilBatchEnds(probe, () => writer.SetOutputs(Batch), () => { reader.TryGetTelegram(false, out var p); return p; }, expected);
    }

    /// <summary>
    /// Starts a batch that pauses after its first channel, then checks that a reader started meanwhile is blocked
    /// (it would otherwise return the half applied telegram) and returns the complete telegram once the batch is done.
    /// </summary>
    private static void AssertReaderBlocksUntilBatchEnds(BatchProbe probe, Action writeBatch, Func<byte[]> readTelegram, byte[] expectedPayload)
    {
        var writerTask = Task.Run(writeBatch);
        probe.MidBatch.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the batch must reach its second channel");

        var readerTask = Task.Run(() => (byte[])readTelegram().Clone());
        readerTask.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the reader must wait for the running batch");

        probe.Release.Set();
        writerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Result.Should().Equal(expectedPayload);
    }

    private MK4 CreateMK4(string address) => new("MK4", address, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

    private MK5 CreateMK5() => new("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

    private MK6 CreateMK6() => new("MK6", MK6.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
}
