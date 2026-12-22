using BrickController2.BusinessLogic;
using BrickController2.DeviceManagement;
using BrickController2.Tests.DeviceManagement;
using FluentAssertions;
using Moq;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Xunit;

namespace BrickController2.Tests.BusinessLogic;

/// <summary>
/// Tests of the OutputBatch: grouping per device and the handling of devices that share a telegram.
/// </summary>
// the observer registry is static: classes that publish through it run one after the other
[Collection("DeviceOutputObservers")]
public class OutputBatchTests
{
    /// <summary>
    /// Creates a device that records whether the given lock was held by the thread that set its outputs.
    /// </summary>
    private static Mock<PlayLogicTests.BatchRecordingDevice> CreateDevice(string name, object? sharedLock, List<(string Device, bool LockHeld)> log, object lockToCheck)
    {
        var mock = new Mock<PlayLogicTests.BatchRecordingDevice>(name, name) { CallBase = true };
        mock.SetupGet(d => d.SharedOutputLock).Returns(sharedLock);
        mock.Setup(d => d.SetOutput(It.IsAny<int>(), It.IsAny<float>()))
            .Callback(() => log.Add((name, Monitor.IsEntered(lockToCheck))));
        return mock;
    }

    [Fact]
    public void Apply_NothingAdded_DoesNothing()
    {
        var batch = new OutputBatch();

        var act = batch.Apply;

        act.Should().NotThrow();
    }

    [Fact]
    public void Apply_OutputsOfSeveralDevices_GivesEachDeviceOneBatchInOrder()
    {
        var shared = new object();
        var log = new List<(string, bool)>();
        var device1 = CreateDevice("device1", null, log, shared).Object;
        var device2 = CreateDevice("device2", null, log, shared).Object;
        var batch = new OutputBatch();

        batch.Add(device1, 0, 1f);
        batch.Add(device2, 3, 0.5f);
        batch.Add(device1, 1, -1f);
        batch.Apply();

        device1.Batches.Should().ContainSingle().Which.Should().Equal(new ChannelOutput(0, 1f), new ChannelOutput(1, -1f));
        device2.Batches.Should().ContainSingle().Which.Should().Equal(new ChannelOutput(3, 0.5f));
    }

    [Fact]
    public void Apply_DevicesSharingALock_AreSetWhileHoldingThatLock()
    {
        var shared = new object();
        var log = new List<(string Device, bool LockHeld)>();
        var device1 = CreateDevice("device1", shared, log, shared).Object;
        var device2 = CreateDevice("device2", shared, log, shared).Object;
        var other = CreateDevice("other", null, log, shared).Object;
        var batch = new OutputBatch();

        batch.Add(device1, 0, 1f);
        batch.Add(other, 0, 1f);
        batch.Add(device2, 0, 1f);
        batch.Apply();

        log.Should().Equal(("device1", true), ("device2", true), ("other", false));
        Monitor.IsEntered(shared).Should().BeFalse();
    }

    [Fact]
    public void Apply_Twice_SetsTheOutputsOnlyOnce()
    {
        var device = CreateDevice("device1", null, [], new object()).Object;
        var batch = new OutputBatch();
        batch.Add(device, 0, 1f);

        batch.Apply();
        batch.Apply();

        device.Batches.Should().HaveCount(1);
    }

    /// <summary>
    /// Observer that records the calls for one device only, and whether a lock was held during the call.
    /// </summary>
    private sealed class Recorder(Device device, object lockToCheck) : IDeviceOutputObserver
    {
        public List<(int Channel, float Value, bool LockHeld)> Calls { get; } = [];

        public void OnOutputChanged(Device source, int channel, float value)
        {
            if (ReferenceEquals(source, device))
            {
                Calls.Add((channel, value, Monitor.IsEntered(lockToCheck)));
            }
        }
    }

    [Fact]
    public void Apply_PublishesEveryChannelOfTheBatchOnceInOrder()
    {
        var device = CreateDevice("device1", null, [], new object()).Object;
        var recorder = new Recorder(device, new object());
        using var registration = DeviceOutputObservers.Add(recorder);
        var batch = new OutputBatch();

        batch.Add(device, 2, 0.5f);
        batch.Add(device, 0, 1f);
        batch.Add(device, 1, -1f);
        batch.Apply();

        recorder.Calls.Select(c => (c.Channel, c.Value)).Should().Equal((2, 0.5f), (0, 1f), (1, -1f));
    }

    [Fact]
    public void Apply_DevicesSharingALock_PublishAfterTheLockWasReleased()
    {
        var shared = new object();
        var device1 = CreateDevice("device1", shared, [], shared).Object;
        var device2 = CreateDevice("device2", shared, [], shared).Object;
        var recorder1 = new Recorder(device1, shared);
        var recorder2 = new Recorder(device2, shared);
        using var registration1 = DeviceOutputObservers.Add(recorder1);
        using var registration2 = DeviceOutputObservers.Add(recorder2);
        var batch = new OutputBatch();

        batch.Add(device1, 0, 1f);
        batch.Add(device2, 1, 0.5f);
        batch.Add(device1, 1, -1f);
        batch.Apply();

        recorder1.Calls.Should().Equal((0, 1f, false), (1, -1f, false));
        recorder2.Calls.Should().Equal((1, 0.5f, false));
    }
}
