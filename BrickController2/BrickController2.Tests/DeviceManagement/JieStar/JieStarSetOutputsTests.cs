using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.JieStar;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.JieStar;

/// <summary>
/// Tests of Device.SetOutputs for the JieStar devices: same payload as single SetOutput calls, argument checks,
/// and the telegram reader never seeing a half applied batch.
/// </summary>
public sealed class JieStarSetOutputsTests : JieStarDatagramTestsBase
{
    private static readonly ChannelOutput[] Batch = [new(0, 1f), new(1, -1f), new(2, 0.5f), new(7, -0.5f)];

    /// <summary>
    /// SCM 8 that pauses the writer in the middle of a batch (while processing the second channel).
    /// </summary>
    private sealed class ProbedSCM8(string name, string address, IDeviceRepository repository, IBluetoothLEService ble, IJieStarPlatformService platform, IJieStarDeviceManager manager)
        : JieStarSCM8(name, address, repository, ble, platform, manager)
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
    public void SCM8_SetOutputs_GivesSamePayloadAsSetOutput()
    {
        var single = CreateSCM8();
        foreach (var o in Batch) { single.SetOutput(o.Channel, o.Value); }

        var batched = CreateSCM8();
        batched.SetOutputs(Batch);

        Payload(batched).Should().Equal(Payload(single));
        Payload(batched).Should().NotEqual(Payload(CreateSCM8()));
    }

    [Fact]
    public void SCM4_SetOutputs_GivesSamePayloadAsSetOutput()
    {
        ChannelOutput[] batch = [new(0, 1f), new(1, -1f), new(3, 0.5f)];
        var single = CreateSCM4();
        foreach (var o in batch) { single.SetOutput(o.Channel, o.Value); }

        var batched = CreateSCM4();
        batched.SetOutputs(batch);

        Payload(batched).Should().Equal(Payload(single));
        Payload(batched).Should().NotEqual(Payload(CreateSCM4()));
    }

    [Fact]
    public void SetOutputs_LastValueOfSameChannelWins()
    {
        var expected = CreateSCM8();
        expected.SetOutput(0, -1f);

        var device = CreateSCM8();
        device.SetOutputs([new(0, 1f), new(0, -1f)]);

        Payload(device).Should().Equal(Payload(expected));
    }

    [Fact]
    public void SetOutputs_IllegalChannel_ThrowsAndAppliesNothing()
    {
        var device = CreateSCM8();

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        Payload(device).Should().Equal(Payload(CreateSCM8()));
    }

    [Fact]
    public void TryGetTelegram_BlocksWhileBatchIsInProgress()
    {
        var expectedDevice = CreateSCM8();
        expectedDevice.SetOutputs(Batch);
        var expected = Payload(expectedDevice);

        var device = new ProbedSCM8("SCM8", JieStarSCM8.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _jieStarPlatformService, _manager.Object) { Armed = true };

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
    private static byte[] Payload(JieStarBase device)
    {
        device.TryGetTelegram(false, out var payload);
        return (byte[])payload.Clone();
    }

    private JieStarSCM8 CreateSCM8() => new("SCM8", JieStarSCM8.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _jieStarPlatformService, _manager.Object);

    private JieStarSCM4 CreateSCM4() => new("SCM4", JieStarSCM4.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _jieStarPlatformService, _manager.Object);
}
