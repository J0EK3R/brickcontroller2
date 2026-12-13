// Tests that the SequencePlayer reports the values it applies to the output observers.
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using FluentAssertions;
using Moq;
using System.Collections.Generic;
using Xunit;

namespace BrickController2.Tests.BusinessLogic;

// the observer registry is static: classes that use it run one after the other
[Collection("DeviceOutputObservers")]
public class SequencePlayerObserverTests
{
    private const string DeviceId = "device-1";

    /// <summary>
    /// Records the changes of one device only (the observer registry is static).
    /// </summary>
    private sealed class Recorder(Device device) : IDeviceOutputObserver
    {
        public List<(int Channel, float Value)> Calls { get; } = [];

        public void OnOutputChanged(Device source, int channel, float value)
        {
            if (ReferenceEquals(source, device))
            {
                lock (Calls) { Calls.Add((channel, value)); }
            }
        }
    }

    private readonly Mock<Device> _deviceMock = new("FakeDevice", "00:00:00:00:00:00", Mock.Of<IDeviceRepository>());
    private readonly SequencePlayer _player;

    public SequencePlayerObserverTests()
    {
        var deviceManager = new Mock<IDeviceManager>();
        deviceManager.Setup(dm => dm.GetDeviceById(DeviceId)).Returns(_deviceMock.Object);
        _player = new SequencePlayer(deviceManager.Object);
    }

    [Fact]
    public void StopSequence_PublishesZero()
    {
        var recorder = new Recorder(_deviceMock.Object);
        using var reg = DeviceOutputObservers.Add(recorder);
        _player.StartSequence(DeviceId, 1, false, new Sequence());

        _player.StopSequence(DeviceId, 1);

        _deviceMock.Verify(d => d.SetOutput(1, 0f), Times.Once);
        recorder.Calls.Should().Equal((1, 0f));
    }

    [Fact]
    public void ToggleSequence_OffPublishesZero()
    {
        var recorder = new Recorder(_deviceMock.Object);
        using var reg = DeviceOutputObservers.Add(recorder);

        _player.ToggleSequence(DeviceId, 2, false, new Sequence()); // starts, nothing applied yet
        _player.ToggleSequence(DeviceId, 2, false, new Sequence()); // stops

        recorder.Calls.Should().Equal((2, 0f));
    }
}
