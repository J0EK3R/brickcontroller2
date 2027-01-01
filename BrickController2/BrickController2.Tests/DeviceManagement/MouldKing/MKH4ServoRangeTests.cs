// Tests of the larger servo range of the MKH4.0 (max servo angle up to 360000 degrees = 1000 turns): the limit each
// device reports, the position units without overflow, the T303 position message for huge targets and the clamp of a
// configured angle to the limit of the device. A scripted fake BLE stack and a manual clock are used.

using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Servo range of <see cref="MKH4"/> and of the shared base class <see cref="MKControlPlusBase"/>.
/// </summary>
public class MKH4ServoRangeTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// A four port hub that keeps the default limit of the base class (as the MKH6.0 does).
    /// </summary>
    private sealed class DefaultLimitHub : MKControlPlusBase
    {
        public DefaultLimitHub(FakeMkh4Hub hub, TimeProvider time)
            : base("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, 4, time)
        {
        }

        public override DeviceType DeviceType => DeviceType.MKH4;
    }

    /// <summary>
    /// Connects the device with channel 0 as servo and returns it with the link of the fake hub.
    /// </summary>
    private static async Task<(T Device, FakeMkh4Hub Hub)> ConnectAsync<T>(Func<FakeMkh4Hub, ManualTimeProvider, T> create, int maxAngle)
        where T : MKControlPlusBase
    {
        var hub = new FakeMkh4Hub(_ => new FakeLinkScript());
        var time = new ManualTimeProvider();
        var device = create(hub, time);
        hub.StateProbe = () => device.DeviceState;

        var configs = new[]
        {
            new ChannelConfiguration { Channel = 0, ChannelOutputType = ChannelOutputType.ServoMotor, MaxServoAngle = maxAngle, ServoBaseAngle = 0 },
        };

        var task = device.ConnectAsync(false, _ => { }, configs, true, false, TestToken);
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < WaitLimit)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestToken);
        }

        (await task).Should().Be(DeviceConnectionResult.Ok);
        return (device, hub);
    }

    private static Task<(MKH4 Device, FakeMkh4Hub Hub)> ConnectMkh4Async(int maxAngle)
        => ConnectAsync((hub, time) =>
        {
            var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, time);
            return device;
        }, maxAngle);

    /// <summary>
    /// Position messages (T303) written so far, in order.
    /// </summary>
    private static List<string> PositionMessages(FakeMkh4Hub hub)
        => hub.Links[0].Writes.Where(w => w.StartsWith("T303", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// Target of port A in a position message: 8 hex digits after the 4 hex digit speed field, the top bit of the
    /// speed field is the direction (set = positive).
    /// </summary>
    private static long TargetOfPortA(string message)
    {
        var magnitude = Convert.ToInt64(message.Substring(8, 8), 16);
        var positive = (Convert.ToInt32(message.Substring(4, 4), 16) & 0x8000) != 0;
        return positive ? magnitude : -magnitude;
    }

    /// <summary>
    /// Waits for the next position message whose target of port A differs from the centre (0).
    /// </summary>
    private static async Task<string> NextMoveAsync(FakeMkh4Hub hub, int alreadySeen)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < WaitLimit)
        {
            var found = PositionMessages(hub).Skip(alreadySeen).FirstOrDefault(m => TargetOfPortA(m) != 0);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(5, TestToken);
        }

        throw new TimeoutException("no position message with a target arrived");
    }

    [Fact]
    public void Limit_OfTheMkh4_Is1000Turns_ForEveryChannel()
    {
        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), new FakeMkh4Hub(_ => new FakeLinkScript()));

        for (var channel = 0; channel < MKH4.CHANNEL_COUNT; channel++)
        {
            device.GetMaxServoAngleLimit(channel).Should().Be(360000);
        }
    }

    [Fact]
    public void Limit_OfTheMkh6AndTheBaseClass_StaysAt180()
    {
        var hub = new FakeMkh4Hub(_ => new FakeLinkScript());
        new MKH6("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub)
            .GetMaxServoAngleLimit(0).Should().Be(180);
        new DefaultLimitHub(hub, TimeProvider.System)
            .GetMaxServoAngleLimit(3).Should().Be(180);
    }

    [Fact]
    public void Limit_OfOtherDevices_IsTheDefault()
    {
        // the default of the base class, no other device overrides it
        typeof(Device).GetMethod(nameof(Device.GetMaxServoAngleLimit))!.IsVirtual.Should().BeTrue();
        ControllerDefaults.DEFAULT_MAX_SERVO_ANGLE_LIMIT.Should().Be(180);
        var overriding = typeof(Device).Assembly.GetTypes()
            .Where(t => t.GetMethod(nameof(Device.GetMaxServoAngleLimit))?.DeclaringType == t)
            .Select(t => t.Name);
        overriding.Should().BeEquivalentTo(nameof(Device), nameof(MKControlPlusBase));
    }

    [Theory]
    [InlineData(MKControlPlusMotorType.XL, 360000, 594_000_000)]
    [InlineData(MKControlPlusMotorType.L, 360000, 395_000_000)]
    [InlineData(MKControlPlusMotorType.M, 360000, 395_000_000)]
    [InlineData(MKControlPlusMotorType.XL, -360000, -594_000_000)]
    public async Task AngleToPosition_AtTheLimit_GivesTheUnitsOfTheMotorType_WithoutOverflow(MKControlPlusMotorType type, int angle, int expected)
    {
        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), new FakeMkh4Hub(_ => new FakeLinkScript()));
        await device.UpdateDeviceSettingsAsync([new NamedSetting { Name = MKControlPlusConfig.MotorTypeName(0), Value = type }]);

        var units = device.AngleToPosition(0, angle);

        // 360000 degrees = 1000 turns, the unit counts per turn are 594000 (XL) and about 395000 (L, M)
        units.Should().Be(expected);
        Math.Abs((long)units).Should().BeLessThan(int.MaxValue);
    }

    [Fact]
    public void AngleToPosition_AboveTheIntRange_IsLimitedInsteadOfWrappingAround()
    {
        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), new FakeMkh4Hub(_ => new FakeLinkScript()));

        device.AngleToPosition(0, 5_000_000.0).Should().Be(int.MaxValue);
        device.AngleToPosition(0, -5_000_000.0).Should().Be(-int.MaxValue);
    }

    [Theory]
    [InlineData(297_000_000)]
    [InlineData(594_000_000)]
    [InlineData(-594_000_000)]
    public void PositionPayload_OfAHugeTarget_HasEightHexDigits_AndTheDirectionBit(int target)
    {
        var payload = MKH4.BuildPositionPayload([target, null, null, null], 0.625f)!;

        payload.Should().HaveLength(48);
        Convert.ToInt64(payload.Substring(4, 8), 16).Should().Be(Math.Abs((long)target));
        ((Convert.ToInt32(payload.Substring(0, 4), 16) & 0x8000) != 0).Should().Be(target > 0);
        MKH4.BuildMessage('3', payload).Should().HaveLength(53);
    }

    [Fact]
    public async Task Servo_AtFullValueAndTheLimit_SendsTheTargetOf1000Turns()
    {
        var (device, hub) = await ConnectMkh4Async(maxAngle: 360000);

        device.SetOutput(0, 1f);
        var message = await NextMoveAsync(hub, 0);

        message.Should().HaveLength(53);
        TargetOfPortA(message).Should().Be(594_000_000);

        device.SetOutput(0, -0.5f);
        TargetOfPortA(await NextMoveAsync(hub, PositionMessages(hub).Count)).Should().Be(-297_000_000);
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task Servo_WithAnAngleAboveTheLimit_IsLimitedToTheLimit()
    {
        var (device, hub) = await ConnectMkh4Async(maxAngle: 5_000_000);

        device.SetOutput(0, 1f);

        TargetOfPortA(await NextMoveAsync(hub, 0)).Should().Be(594_000_000);
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task Servo_OnADeviceWithTheDefaultLimit_NeverGoesBeyond180Degrees()
    {
        var (device, hub) = await ConnectAsync((h, time) => new DefaultLimitHub(h, time), maxAngle: 360000);

        device.SetOutput(0, 1f);

        // 180 degrees of an XL motor = 297000 units
        TargetOfPortA(await NextMoveAsync(hub, 0)).Should().Be(297_000);
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task Servo_WithoutConfiguredAngle_FallsBackTo90Degrees()
    {
        var (device, hub) = await ConnectMkh4Async(maxAngle: 0);

        device.SetOutput(0, 1f);

        TargetOfPortA(await NextMoveAsync(hub, 0)).Should().Be(148_500);
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task Servo_NormalRange_SendsTheSameTargetAsBefore()
    {
        var (device, hub) = await ConnectMkh4Async(maxAngle: 90);

        device.SetOutput(0, 1f);
        var message = await NextMoveAsync(hub, 0);

        // 90 degrees = 148500 units = 0x0002 4414, speed field = direction bit + 62.5 % of 0x7FFF
        message.Should().HaveLength(53);
        TargetOfPortA(message).Should().Be(148_500);
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task Calibrate_AfterAMoveOf1000Turns_IsRefused_AndChangesNothing()
    {
        var (device, hub) = await ConnectMkh4Async(maxAngle: 360000);
        device.SetOutput(0, 1f);
        await NextMoveAsync(hub, 0);

        var result = await device.AutoCalibrateOutputAsync(0, TestToken);

        // the calibration only knows +/- 180 degrees, as before
        result.Success.Should().BeFalse();
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task Disconnect_SendsAnAllZeroSpeedMessage_BeforeTheLinkIsClosed()
    {
        var (device, hub) = await ConnectMkh4Async(maxAngle: 360000);
        device.SetOutput(0, 1f);
        await NextMoveAsync(hub, 0);

        await device.DisconnectAsync();

        var writes = hub.Links[0].Writes;
        var stop = writes.ToList().FindLastIndex(w => System.Text.RegularExpressions.Regex.IsMatch(w, @"^T144(.0000){4}W$"));
        stop.Should().BeGreaterThan(writes.ToList().FindLastIndex(w => w.StartsWith("T303", StringComparison.Ordinal)),
            "the stop message that cancels a running move follows the last position message");
        writes[^1].Should().Be("T002W", "the session end is the last write before the link closes");
    }
}

/// <summary>
/// A message that was started is written completely, also if the disconnect cancels the output loop between its packets.
/// </summary>
public class MKH4MessageCompletionTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// Connects an MKH4 with servo A whose link holds the second packet of a position message until the test allows it.
    /// </summary>
    private static async Task<(MKH4 Device, FakeMkh4Hub Hub)> ConnectAsync(Func<byte[], CancellationToken, Task> gate)
    {
        var hub = new FakeMkh4Hub(_ => new FakeLinkScript { PacketGate = gate });
        var time = new ManualTimeProvider();
        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, time);
        hub.StateProbe = () => device.DeviceState;

        var configs = new[] { new ChannelConfiguration { Channel = 0, ChannelOutputType = ChannelOutputType.ServoMotor, MaxServoAngle = 90 } };
        var connect = device.ConnectAsync(false, _ => { }, configs, true, false, TestToken);
        var watch = Stopwatch.StartNew();
        while (!connect.IsCompleted && watch.Elapsed < WaitLimit)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestToken);
        }

        (await connect).Should().Be(DeviceConnectionResult.Ok);
        return (device, hub);
    }

    /// <summary>
    /// True for the second packet of a position message with a real target (the centre moves of the connect are not held).
    /// </summary>
    private static bool IsSecondPacketOfTheMove(byte[] packet, string? lastFirstPacket)
        => lastFirstPacket is not null && lastFirstPacket.StartsWith("T303", StringComparison.Ordinal) && packet[0] != (byte)'T' && packet.Length > 1;

    [Fact]
    public async Task CancelBetweenTwoPackets_TheMessageIsCompleted_BeforeTheStopAndTheSessionEnd()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        string? lastFirst = null;

        var (device, hub) = await ConnectAsync(async (packet, token) =>
        {
            if (packet[0] == (byte)'T')
            {
                lastFirst = System.Text.Encoding.ASCII.GetString(packet);
            }
            else if (armed && IsSecondPacketOfTheMove(packet, lastFirst))
            {
                armed = false;
                held.TrySetResult();
                // the disconnect cancels the output loop now; a write that honoured that token would be torn
                await release.Task.WaitAsync(token);
            }
        });

        armed = true;
        device.SetOutput(0, 1f);
        await held.Task.WaitAsync(WaitLimit, TestToken);

        var disconnect = device.DisconnectAsync();
        await Task.Delay(200, TestToken); // the loop token is cancelled meanwhile
        release.SetResult();
        await disconnect.WaitAsync(WaitLimit, TestToken);

        var writes = hub.Links[0].Writes;
        var move = writes.ToList().FindLastIndex(w => w.StartsWith("T303", StringComparison.Ordinal));
        var stop = writes.ToList().FindLastIndex(w => System.Text.RegularExpressions.Regex.IsMatch(w, @"^T144(.0000){4}W$"));
        writes[move].Should().HaveLength(53, "the started position message is complete");
        stop.Should().BeGreaterThan(move);
        writes[^1].Should().Be("T002W");

        // no torn message: every 'T' packet is followed by the rest of its message before the next 'T' packet
        var packets = hub.Links[0].Packets.Where(p => p.Length > 1).ToList();
        var sequence = string.Concat(packets);
        sequence.Should().Contain(writes[move] + writes[stop] + "T002W");
    }

    [Fact]
    public async Task AWriteThatHangs_DoesNotBlockTheDisconnectBeyondTheLimit_AndTheStopIsStillSent()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        string? lastFirst = null;

        var (device, hub) = await ConnectAsync(async (packet, token) =>
        {
            if (packet[0] == (byte)'T')
            {
                lastFirst = System.Text.Encoding.ASCII.GetString(packet);
            }
            else if (armed && IsSecondPacketOfTheMove(packet, lastFirst))
            {
                armed = false;
                held.TrySetResult();
                // never answers, only the time limit of the write ends it
                await Task.Delay(Timeout.Infinite, token);
            }
        });

        armed = true;
        device.SetOutput(0, 1f);
        await held.Task.WaitAsync(WaitLimit, TestToken);

        var watch = Stopwatch.StartNew();
        await device.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(8), TestToken);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(6));
        var writes = hub.Links[0].Writes;
        writes.Should().Contain(w => System.Text.RegularExpressions.Regex.IsMatch(w, @"^T144(.0000){4}W$"));
        writes[^1].Should().Be("T002W");
    }
}
