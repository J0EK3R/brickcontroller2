using BrickController2.BusinessLogic;
using BrickController2.DeviceManagement;
using BrickController2.Tests.DeviceManagement;
using FluentAssertions;
using Moq;
using System.Collections.Generic;
using System.Threading;
using Xunit;

namespace BrickController2.Tests.BusinessLogic;

/// <summary>
/// Tests of the OutputBatch: grouping per device and the handling of devices that share a telegram.
/// </summary>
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
}
