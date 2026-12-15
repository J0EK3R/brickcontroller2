// Tests of SequencePlayer.StopAllSequences: every running sequence is removed and its channel reset exactly once.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.BusinessLogic;

public class SequencePlayerStopAllTests
{
    private readonly Mock<Device> _device1 = new("FakeDevice1", "00:00:00:00:00:01", Mock.Of<IDeviceRepository>());
    private readonly Mock<Device> _device2 = new("FakeDevice2", "00:00:00:00:00:02", Mock.Of<IDeviceRepository>());
    private readonly SequencePlayer _player;

    public SequencePlayerStopAllTests()
    {
        var deviceManager = new Mock<IDeviceManager>();
        deviceManager.Setup(dm => dm.GetDeviceById("d1")).Returns(_device1.Object);
        deviceManager.Setup(dm => dm.GetDeviceById("d2")).Returns(_device2.Object);
        _player = new SequencePlayer(deviceManager.Object);
    }

    [Fact]
    public void StopAllSequences_ResetsEveryRunningChannel()
    {
        _player.StartSequence("d1", 0, false, new Sequence());
        _player.StartSequence("d1", 3, false, new Sequence());
        _player.StartSequence("d2", 1, false, new Sequence());

        _player.StopAllSequences();

        _device1.Verify(d => d.SetOutput(0, 0f), Times.Once);
        _device1.Verify(d => d.SetOutput(3, 0f), Times.Once);
        _device2.Verify(d => d.SetOutput(1, 0f), Times.Once);
    }

    [Fact]
    public void StopAllSequences_DoesNothing_WhenNoSequenceIsRunning()
    {
        _player.StopAllSequences();

        _device1.Verify(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>()), Times.Never);
    }

    [Fact]
    public void StopAllSequences_CalledTwice_ResetsOnlyOnce()
    {
        _player.StartSequence("d1", 0, false, new Sequence());

        _player.StopAllSequences();
        _player.StopAllSequences();

        _device1.Verify(d => d.SetOutput(0, 0f), Times.Once);
    }

    [Fact]
    public void StopAllSequences_ContinuesWithTheOtherChannels_WhenOneDeviceFails()
    {
        _device1.Setup(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>())).Throws<InvalidOperationException>();
        _player.StartSequence("d1", 0, false, new Sequence());
        _player.StartSequence("d2", 0, false, new Sequence());

        var exception = Record.Exception(_player.StopAllSequences);

        exception.Should().BeNull();
        _device2.Verify(d => d.SetOutput(0, 0f), Times.Once);
    }

    [Fact]
    public async Task StopAllSequences_StopsTheRunningPlayer_SoNothingIsDrivenAgain()
    {
        var written = new ConcurrentQueue<float>();
        _device1.Setup(d => d.SetOutput(0, It.IsAny<float>())).Callback<int, float>((_, v) => written.Enqueue(v));
        var sequence = new Sequence { Loop = true };
        sequence.ControlPoints.Add(new SequenceControlPoint { Value = 0.7f, DurationMs = 1000 });
        _player.StartPlayer();
        try
        {
            _player.StartSequence("d1", 0, false, sequence);
            await WaitUntilAsync(() => written.ToArray().Contains(0.7f));

            _player.StopAllSequences();
            var countAfterStop = written.Count;
            await Task.Delay(250, TestContext.Current.CancellationToken); // five player ticks

            written.Count.Should().Be(countAfterStop, "a removed sequence must not be re-driven");
            written.ToArray()[^1].Should().Be(0f);
        }
        finally
        {
            _player.StopPlayer();
        }
    }

    // polls (real time) until the condition holds, at most five seconds
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition must become true");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
