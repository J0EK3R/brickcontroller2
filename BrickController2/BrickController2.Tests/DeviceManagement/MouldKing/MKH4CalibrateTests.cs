// Tests of the MKH4.0 "Auto calibrate" ("center here"): it is done in software, so the module counter is never
// reset (T028XX), the returned base angle reproduces the shaft position after a reconnect, and refusals are
// reported. A scripted fake BLE stack and a manual clock are used.

using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// "Center here" behaviour of <see cref="MKH4"/>.
/// </summary>
public class MKH4CalibrateTests
{
    /// <summary>
    /// Encoder units per degree of the default motor type XL.
    /// </summary>
    private const int UnitsPerDegree = 1650;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// Connects a device with channel 0 as servo (given base angle and max angle) and channel 1 as normal motor.
    /// </summary>
    private static async Task<(MKH4 Device, FakeMkh4Hub Hub)> ConnectAsync(int baseAngle, int maxAngle)
    {
        var hub = new FakeMkh4Hub(_ => new FakeLinkScript());
        var time = new ManualTimeProvider();
        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, time);
        hub.StateProbe = () => device.DeviceState;

        var configs = new[]
        {
            new ChannelConfiguration { Channel = 0, ChannelOutputType = ChannelOutputType.ServoMotor, MaxServoAngle = maxAngle, ServoBaseAngle = baseAngle },
            new ChannelConfiguration { Channel = 1, ChannelOutputType = ChannelOutputType.NormalMotor },
        };

        var task = device.ConnectAsync(false, _ => { }, configs, false, false, TestToken);
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestToken);
        }

        (await task).Should().Be(DeviceConnectionResult.Ok);
        return (device, hub);
    }

    [Fact]
    public async Task Calibrate_RightAfterTheBaseAngle_ReturnsThatBaseAngle_AndSendsNoReset()
    {
        var (device, hub) = await ConnectAsync(baseAngle: 5, maxAngle: 90);

        var result = await device.AutoCalibrateOutputAsync(0, TestToken);

        result.Success.Should().BeTrue();
        ((int)(result.BaseServoAngle * 180)).Should().Be(5);

        // the module counter is never reset (T028 = request 8)
        hub.Links[0].Writes.Should().NotContain(w => w.StartsWith("T028"));
    }

    [Theory]
    [InlineData(5, 1f, 95)]
    [InlineData(5, -1f, -85)]
    [InlineData(0, 0.5f, 45)]
    [InlineData(-20, 1f, 70)]
    public async Task Calibrate_AfterAServoCommand_ReturnsThePositionAsBaseAngle(int baseAngle, float value, int expected)
    {
        var (device, _) = await ConnectAsync(baseAngle, maxAngle: 90);

        device.SetOutput(0, value);
        var result = await device.AutoCalibrateOutputAsync(0, TestToken);

        result.Success.Should().BeTrue();
        ((int)(result.BaseServoAngle * 180)).Should().Be(expected);
    }

    [Fact]
    public async Task Calibrate_NewCenterIsTheOldPosition_SoValueZeroHoldsIt()
    {
        var (device, _) = await ConnectAsync(baseAngle: 5, maxAngle: 90);
        device.SetOutput(0, 1f); // shaft at 95 degrees

        await device.AutoCalibrateOutputAsync(0, TestToken);
        device.SetOutput(0, 0.5f); // 50 % of 90 degrees from the new center

        // a second calibration now returns 95 + 45 = 140
        var result = await device.AutoCalibrateOutputAsync(0, TestToken);
        ((int)(result.BaseServoAngle * 180)).Should().Be(140);
    }

    [Fact]
    public async Task Calibrate_AfterTheOutputLoopRestarted_StartsFromTheCenterNotFromTheOldTarget()
    {
        var (device, _) = await ConnectAsync(baseAngle: 5, maxAngle: 90);
        device.SetOutput(0, 1f); // target 95 degrees

        // a new lease restarts the output loop, which drives the shaft back to the center (5 degrees);
        // the restart method is private to the base class, so it is called by reflection
        var restart = typeof(BluetoothDevice).GetMethod("StartOutputTaskAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)restart.Invoke(device, null)!;
        await Task.Delay(200, TestToken); // the loop start runs on a pool thread

        var result = await device.AutoCalibrateOutputAsync(0, TestToken);

        result.Success.Should().BeTrue();
        ((int)(result.BaseServoAngle * 180)).Should().Be(5);
    }

    [Fact]
    public async Task Calibrate_PositionBeyond180Degrees_IsRefused()
    {
        var (device, _) = await ConnectAsync(baseAngle: 100, maxAngle: 90);
        device.SetOutput(0, 1f); // 190 degrees

        var result = await device.AutoCalibrateOutputAsync(0, TestToken);

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task Calibrate_ChannelWithoutKnownCenter_IsRefused()
    {
        var (device, _) = await ConnectAsync(baseAngle: 5, maxAngle: 90);

        // channel 1 is a normal motor, it never got a center
        var result = await device.AutoCalibrateOutputAsync(1, TestToken);

        result.Success.Should().BeFalse();
    }

    [Fact]
    public void BaseAngleToValue_SurvivesTheTruncationOfThePage_ForEveryAngle()
    {
        foreach (var angle in Enumerable.Range(-180, 361))
        {
            ((int)(MKH4.BaseAngleToValue(angle) * 180)).Should().Be(angle);
        }
    }
}
