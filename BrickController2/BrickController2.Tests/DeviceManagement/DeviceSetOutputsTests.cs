using BrickController2.DeviceManagement;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using Xunit;

namespace BrickController2.Tests.DeviceManagement;

/// <summary>
/// Tests of the default implementation of Device.SetOutputs.
/// </summary>
public class DeviceSetOutputsTests
{
    /// <summary>
    /// Device that records every SetOutput call.
    /// </summary>
    public abstract class RecordingDevice : Device
    {
        public List<ChannelOutput> Calls { get; } = [];

        protected RecordingDevice(string name, string address)
            : base(name, address, Mock.Of<IDeviceRepository>())
        {
        }

        public override void SetOutput(int channel, float value) => Calls.Add(new ChannelOutput(channel, value));

        // Moq cannot proxy a method with a ReadOnlySpan parameter, so it is sealed to run the default implementation
        public sealed override void SetOutputs(ReadOnlySpan<ChannelOutput> outputs) => base.SetOutputs(outputs);
    }

    [Fact]
    public void SetOutputs_ForwardsEveryOutputToSetOutput_InOrder()
    {
        var device = new Mock<RecordingDevice>("FakeDevice", "00:00:00:00:00:00") { CallBase = true }.Object;

        device.SetOutputs([new(2, 0.5f), new(0, -1f), new(2, 1f)]);

        device.Calls.Should().Equal(new ChannelOutput(2, 0.5f), new ChannelOutput(0, -1f), new ChannelOutput(2, 1f));
    }
}
