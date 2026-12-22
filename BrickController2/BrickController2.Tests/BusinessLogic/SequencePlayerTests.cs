using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Tests.DeviceManagement;
using FluentAssertions;
using Moq;
using System.Reflection;
using Xunit;

namespace BrickController2.Tests.BusinessLogic;

/// <summary>
/// Tests of the tick processing of the SequencePlayer.
/// </summary>
public class SequencePlayerTests
{
    private readonly Mock<IDeviceManager> _deviceManager = new();

    private static Sequence CreateSequence(float value) => new()
    {
        Loop = true,
        ControlPoints = [new SequenceControlPoint { Value = value, DurationMs = 1000 }]
    };

    private DeviceSetOutputsTests.RecordingDevice CreateDevice(string id)
    {
        var device = new Mock<DeviceSetOutputsTests.RecordingDevice>(id, id) { CallBase = true }.Object;
        _deviceManager.Setup(m => m.GetDeviceById(id)).Returns(device);
        return device;
    }

    /// <summary>
    /// Runs one tick of the player without the timer, so the test does not depend on timing.
    /// </summary>
    private static void ProcessOneTick(SequencePlayer player)
        => typeof(SequencePlayer).GetMethod("ProcessSequences", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, null);

    [Fact]
    public void ProcessSequences_SequencesStartedTogether_AllRunInTheFirstTick()
    {
        var player = new SequencePlayer(_deviceManager.Object);
        var device1 = CreateDevice("device1");
        var device2 = CreateDevice("device2");
        player.StartSequence("device1", 0, false, CreateSequence(0.5f));
        player.StartSequence("device2", 1, false, CreateSequence(-0.5f));

        ProcessOneTick(player);

        device1.Calls.Should().Equal(new ChannelOutput(0, 0.5f));
        device2.Calls.Should().Equal(new ChannelOutput(1, -0.5f));
    }
}
