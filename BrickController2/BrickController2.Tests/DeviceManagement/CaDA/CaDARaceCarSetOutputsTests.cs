using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.CaDA;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.CaDA;

/// <summary>
/// Tests of Device.SetOutputs for the CaDA RaceCar: same values as single SetOutput calls, argument checks,
/// and the telegram encoder never seeing a half applied batch.
/// </summary>
public sealed class CaDARaceCarSetOutputsTests
{
    private static readonly ChannelOutput[] Batch = [new(0, 0.5f), new(1, -1f), new(2, 1f), new(3, 0.2f)];

    /// <summary>
    /// Encoder that returns the values it was asked to encode as floats, so the test can inspect them.
    /// </summary>
    private sealed class RecordingEncoder : IMessageEncoder
    {
        public byte[] Encode(ReadOnlySpan<Half> values, bool connectDevice = false)
            => values.ToArray().SelectMany(v => BitConverter.GetBytes((float)v)).ToArray();

        public void Initialize()
        {
        }
    }

    private sealed class RecordingEncoderFactory : IMessageEncoderFactory
    {
        public IMessageEncoder Create(ReadOnlySpan<byte> deviceData) => new RecordingEncoder();
    }

    /// <summary>
    /// RaceCar that exposes the telegram of the output loop and can pause the writer in the middle of a batch.
    /// </summary>
    private sealed class TestRaceCar(IDeviceRepository repository, IBluetoothLEService ble)
        : CaDARaceCar("CaDA", "00:11:22:33:44:55", [], repository, ble, new RecordingEncoderFactory())
    {
        private int _calls;

        public ManualResetEventSlim MidBatch { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        /// <summary>
        /// Switched on after construction, so only the batch under test is paused.
        /// </summary>
        public bool Armed { get; set; }

        /// <summary>
        /// The values the output loop would encode now.
        /// </summary>
        public float[] Values()
        {
            TryGetTelegram(false, out var data);
            return Enumerable.Range(0, data.Length / sizeof(float)).Select(i => BitConverter.ToSingle(data, i * sizeof(float))).ToArray();
        }

        /// <summary>
        /// Pauses the writer while it applies the second channel of a batch.
        /// </summary>
        public override void SetOutput(int channelNo, float value)
        {
            if (Armed && Interlocked.Increment(ref _calls) == 2)
            {
                MidBatch.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
            base.SetOutput(channelNo, value);
        }
    }

    [Fact]
    public void SetOutputs_GivesSameValuesAsSetOutput()
    {
        var single = CreateDevice();
        foreach (var o in Batch) { single.SetOutput(o.Channel, o.Value); }

        var batched = CreateDevice();
        batched.SetOutputs(Batch);

        batched.Values().Should().Equal(single.Values());
        batched.Values().Should().Equal(0.5f, -1f, 1f, 0f);
    }

    [Fact]
    public void SetOutputs_LastValueOfSameChannelWins()
    {
        var device = CreateDevice();

        device.SetOutputs([new(0, 1f), new(0, -1f)]);

        device.Values()[0].Should().Be(-1f);
    }

    [Fact]
    public void SetOutputs_IllegalChannel_ThrowsAndAppliesNothing()
    {
        var device = CreateDevice();

        Action action = () => device.SetOutputs([new(0, 1f), new(device.NumberOfChannels, 1f)]);

        action.Should().Throw<ArgumentOutOfRangeException>();
        device.Values().Should().OnlyContain(v => v == 0f);
    }

    [Fact]
    public void TryGetTelegram_BlocksWhileBatchIsInProgress()
    {
        var device = CreateDevice();
        device.Armed = true;

        var writerTask = Task.Run(() => device.SetOutputs(Batch));
        device.MidBatch.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the batch must reach its second channel");

        // a reader started meanwhile would encode the half applied values unless it waits for the batch
        var readerTask = Task.Run(() => device.Values());
        readerTask.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the reader must wait for the running batch");

        device.Release.Set();
        writerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        readerTask.Result.Should().Equal(0.5f, -1f, 1f, 0f);
    }

    private static TestRaceCar CreateDevice() => new(Mock.Of<IDeviceRepository>(), Mock.Of<IBluetoothLEService>());
}
