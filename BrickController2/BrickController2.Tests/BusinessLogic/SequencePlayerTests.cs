using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Tests.DeviceManagement;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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

    private PlayLogicTests.BatchRecordingDevice CreateBatchDevice(string id)
    {
        var device = new Mock<PlayLogicTests.BatchRecordingDevice>(id, id) { CallBase = true }.Object;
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

    [Fact]
    public void ProcessSequences_TwoChannelsOfOneDevice_AreSetAsOneBatch()
    {
        var player = new SequencePlayer(_deviceManager.Object);
        var device = CreateBatchDevice("device1");
        player.StartSequence("device1", 0, false, CreateSequence(0.5f));
        player.StartSequence("device1", 1, true, CreateSequence(0.25f));

        ProcessOneTick(player);

        device.Batches.Should().ContainSingle().Which.Should().Equal(new ChannelOutput(0, 0.5f), new ChannelOutput(1, -0.25f));
    }

    [Fact]
    public void ProcessSequences_TwoDevices_GetOneBatchEach()
    {
        var player = new SequencePlayer(_deviceManager.Object);
        var device1 = CreateBatchDevice("device1");
        var device2 = CreateBatchDevice("device2");
        player.StartSequence("device1", 0, false, CreateSequence(0.5f));
        player.StartSequence("device2", 2, false, CreateSequence(1f));
        player.StartSequence("device1", 1, false, CreateSequence(-1f));

        ProcessOneTick(player);

        device1.Batches.Should().ContainSingle().Which.Should().Equal(new ChannelOutput(0, 0.5f), new ChannelOutput(1, -1f));
        device2.Batches.Should().ContainSingle().Which.Should().Equal(new ChannelOutput(2, 1f));
    }

    [Fact]
    public void ProcessSequences_NoSequence_SetsNothing()
    {
        var player = new SequencePlayer(_deviceManager.Object);
        var device = CreateBatchDevice("device1");

        ProcessOneTick(player);

        device.Batches.Should().BeEmpty();
    }

    [Fact]
    public void ProcessSequences_FailingSequence_KeepsOutputsCollectedBefore()
    {
        var player = new SequencePlayer(_deviceManager.Object);
        var device = CreateBatchDevice("device1");
        _deviceManager.Setup(m => m.GetDeviceById("broken")).Throws<InvalidOperationException>();
        player.StartSequence("device1", 0, false, CreateSequence(0.5f));
        player.StartSequence("broken", 0, false, CreateSequence(1f));

        ProcessOneTick(player);

        device.Batches.Should().ContainSingle().Which.Should().Equal(new ChannelOutput(0, 0.5f));
    }

    [Fact]
    public void StopSequence_DuringTick_IsNotOverwrittenByTheValueOfTheTick()
    {
        var player = new SequencePlayer(_deviceManager.Object);
        var device = new Mock<PlayLogicTests.BatchRecordingDevice>("device1", "device1") { CallBase = true };
        _deviceManager.Setup(m => m.GetDeviceById("device1")).Returns(device.Object);
        var received = new List<float>();
        var inSetOutput = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        device.Setup(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>())).Callback((int _, float value) =>
        {
            var isFirstCall = false;
            lock (received)
            {
                isFirstCall = received.Count == 0;
                received.Add(value);
            }

            // block the first call (the value of the tick) until released
            if (isFirstCall)
            {
                inSetOutput.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        player.StartSequence("device1", 0, false, CreateSequence(0.5f));

        var tick = Task.Run(() => ProcessOneTick(player));
        inSetOutput.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the tick must reach the device");
        var stop = Task.Run(() => player.StopSequence("device1", 0));

        // the stop must wait for the running tick, otherwise its zero is overwritten by the value of the tick
        stop.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the stop must wait for the running tick");
        release.Set();
        tick.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        stop.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        lock (received)
        {
            received.Should().Equal(0.5f, 0f);
        }
    }
}
