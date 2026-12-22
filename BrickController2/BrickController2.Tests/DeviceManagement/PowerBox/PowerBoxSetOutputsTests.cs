using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.PowerBox;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.PowerBox;

/// <summary>
/// Tests of Device.SetOutputs for the PowerBox nibble devices (A Series): same payload as single SetOutput calls, argument checks,
/// and the telegram reader never seeing a half applied batch.
/// </summary>
public sealed class PowerBoxSetOutputsTests : PowerBoxDatagramTestsBase
{
    private static readonly ChannelOutput[] Batch = [new(0, 1f), new(1, -1f), new(2, 0.5f), new(3, -0.5f)];

    /// <summary>
    /// A Series that pauses the writer in the middle of a batch (while processing the second channel).
    /// </summary>
    private sealed class ProbedASeries(string name, string address, IDeviceRepository repository, IBluetoothLEService ble, IPowerBoxPlatformService platform, IPowerBoxDeviceManager manager)
        : PowerBoxASeries(name, address, repository, ble, platform, manager)
    {
        private int _calls;

        public ManualResetEventSlim MidBatch { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        /// <summary>
        /// Switched on after construction, because the constructor already processes every channel once.
        /// </summary>
        public bool Armed { get; set; }

        protected override (byte value, bool flag) ProcessChannelValue(int channelNo, float value)
        {
            if (Armed && Interlocked.Increment(ref _calls) == 2)
            {
                MidBatch.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
            return base.ProcessChannelValue(channelNo, value);
        }
    }

    [Fact]
    public void ASeries_SetOutputs_GivesSamePayloadAsSetOutput()
    {
        var single = CreateASeries();
        foreach (var o in Batch) { single.SetOutput(o.Channel, o.Value); }

        var batched = CreateASeries();
        batched.SetOutputs(Batch);

        Payload(batched).Should().Equal(Payload(single));
        Payload(batched).Should().NotEqual(Payload(CreateASeries()));
    }

    [Fact]
    public void SetOutputs_LastValueOfSameChannelWins()
    {
        var expected = CreateASeries();
        expected.SetOutput(0, -1f);

        var device = CreateASeries();
        device.SetOutputs([new(0, 1f), new(0, -1f)]);

        Payload(device).Should().Equal(Payload(expected));
    }

    [Fact]
    public void SetOutputs_IllegalChannel_ThrowsAndAppliesNothing()
    {
        var device = CreateASeries();

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        Payload(device).Should().Equal(Payload(CreateASeries()));
    }

    [Fact]
    public void TryGetTelegram_BlocksWhileBatchIsInProgress()
    {
        var expectedDevice = CreateASeries();
        expectedDevice.SetOutputs(Batch);
        var expected = Payload(expectedDevice);

        var device = new ProbedASeries("PowerBoxASeries", PowerBoxASeries.Device, _deviceRepository.Object, _bluetoothLEService.Object, _powerBoxPlatformService, _manager.Object) { Armed = true };

        var writerTask = Task.Run(() => device.SetOutputs(Batch));
        device.MidBatch.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the batch must reach its second channel");

        // a reader started meanwhile would return the half applied telegram unless it waits for the batch
        var readerTask = Task.Run(() => Payload(device));
        readerTask.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the reader must wait for the running batch");

        device.Release.Set();
        writerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Result.Should().Equal(expected);
    }

    /// <summary>
    /// Returns a copy of the current base telegram of the device.
    /// </summary>
    private static byte[] Payload(PowerBoxBaseNibble device)
    {
        device.TryGetTelegram(false, out var payload);
        return (byte[])payload.Clone();
    }

    private PowerBoxASeries CreateASeries() => new("PowerBoxASeries", PowerBoxASeries.Device, _deviceRepository.Object, _bluetoothLEService.Object, _powerBoxPlatformService, _manager.Object);
}
