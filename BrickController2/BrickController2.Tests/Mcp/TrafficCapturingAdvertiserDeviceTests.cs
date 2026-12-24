// Tests of the traffic capturing advertiser wrapper: calls that are not recorded must still reach the wrapped device.
using System;
using System.Threading.Tasks;
using BrickController2.McpServer.Ble;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The wrapper has to forward <see cref="IBluetoothLEAdvertiserDevice.KeepOnAirAsync"/>, otherwise the default
/// implementation of the interface (a plain delay) would replace the hold of the wrapped advertiser.
/// </summary>
public class TrafficCapturingAdvertiserDeviceTests
{
    [Fact]
    public async Task KeepOnAirAsync_IsForwardedWithTheDurationAndCompletesWithTheInnerTask()
    {
        var buffers = new McpBuffers();
        var innerTask = new TaskCompletionSource();
        var inner = new Mock<IBluetoothLEAdvertiserDevice>();
        inner.Setup(d => d.KeepOnAirAsync(It.IsAny<TimeSpan>())).Returns(innerTask.Task);
        var wrapper = new TrafficCapturingAdvertiserDevice(inner.Object, buffers.Ble);

        var task = wrapper.KeepOnAirAsync(TimeSpan.FromMilliseconds(350));

        inner.Verify(d => d.KeepOnAirAsync(TimeSpan.FromMilliseconds(350)), Times.Once);
        task.IsCompleted.Should().BeFalse("the wrapper must not complete before the wrapped advertiser does");

        innerTask.SetResult();
        await task;
        task.IsCompletedSuccessfully.Should().BeTrue();
    }
}
