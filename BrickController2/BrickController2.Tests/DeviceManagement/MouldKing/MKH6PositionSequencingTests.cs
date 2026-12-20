// Hub-level tests of the position rules of the MKH6.0 (pre-telegram, gap between position messages, no speed message
// while a move runs) and the regression test that the MKH4.0 write sequence did not change. A scripted fake BLE link
// records every message with the reading of the manual clock, the output loop runs on virtual time that the tests advance.

using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Protocols;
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
/// Sequencing of the position messages of <see cref="MKH6"/> (servo on port F) and of <see cref="MKH4"/>.
/// </summary>
public class MKH6PositionSequencingTests
{
    /// <summary>
    /// Encoder units per degree of the default motor type XL.
    /// </summary>
    private const int UnitsPerDegree = 1650;

    /// <summary>
    /// Target of the pre-telegram: 5 degrees below the target.
    /// </summary>
    private const int FiveDegrees = 5 * UnitsPerDegree;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// A written message with the clock reading of its write.
    /// </summary>
    private sealed record Written(string Message, TimeSpan At);

    /// <summary>
    /// Everything a test needs: the device, its manual clock and the fake link.
    /// </summary>
    private sealed record Bench(MKControlPlusBase Device, ManualTimeProvider Time, FakeMkh4Link Link)
    {
        /// <summary>
        /// All complete messages written so far with their clock readings.
        /// </summary>
        public List<Written> Writes()
        {
            var messages = Link.Writes;
            var times = Link.WriteTimes;
            return messages.Select((message, index) => new Written(message, times[index])).ToList();
        }
    }

    /// <summary>
    /// Advances the manual clock in 10 ms steps (and lets the output loop run) until the condition holds.
    /// </summary>
    private static async Task PumpUntilAsync(ManualTimeProvider time, Func<bool> condition, Func<string>? describe = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < WaitLimit)
        {
            time.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(1, TestToken);
        }

        condition().Should().BeTrue($"the condition has to be reached within the time limit (clock {time.Elapsed}) {describe?.Invoke()}");
    }

    /// <summary>
    /// Advances the manual clock by the given virtual time and lets the output loop run.
    /// </summary>
    private static async Task PumpForAsync(ManualTimeProvider time, TimeSpan amount)
    {
        var target = time.Elapsed + amount;
        await PumpUntilAsync(time, () => time.Elapsed >= target);
    }

    /// <summary>
    /// Connects a device with a servo on its last port (base angle 0, max angle 90) and a normal motor on port A.
    /// </summary>
    private static async Task<Bench> ConnectAsync(bool isMkh6 = true, bool answer73 = true, Func<byte[], bool>? refusePacket = null)
    {
        var time = new ManualTimeProvider();
        var script = new FakeLinkScript { Answer73 = answer73, WriteClock = () => time.Elapsed, RefusePacket = refusePacket };
        var hub = new FakeMkh4Hub(_ => script);
        MKControlPlusBase device = isMkh6
            ? new MKH6("YX-0227X6", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, time)
            : new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, time);
        hub.StateProbe = () => device.DeviceState;

        var servoChannel = isMkh6 ? 5 : 3;
        var configs = new[]
        {
            new ChannelConfiguration { Channel = 0, ChannelOutputType = ChannelOutputType.NormalMotor },
            new ChannelConfiguration { Channel = servoChannel, ChannelOutputType = ChannelOutputType.ServoMotor, MaxServoAngle = 90, ServoBaseAngle = 0 },
        };

        var connect = device.ConnectAsync(false, _ => { }, configs, true, false, TestToken);
        await PumpUntilAsync(time, () => connect.IsCompleted);
        (await connect).Should().Be(DeviceConnectionResult.Ok);

        return new Bench(device, time, hub.Links[0]);
    }

    /// <summary>
    /// Target of the last port in a position message, null if the field is idle (speed 0) or the message is no position message.
    /// </summary>
    private static int? LastPortTarget(string message, int channelCount)
    {
        var prefix = channelCount == 6 ? "T483" : "T303";
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        // 12 characters per port: 4 digits speed (bit 0x8000 = positive), 8 digits target
        var field = message.Substring(4 + (channelCount - 1) * 12, 12);
        var speed = Convert.ToInt32(field[..4], 16);
        if ((speed & 0x7FFF) == 0)
        {
            return null;
        }

        var value = Convert.ToInt32(field[4..], 16);
        return (speed & 0x8000) != 0 ? value : -value;
    }

    /// <summary>
    /// All position messages with a target on the last port of the hub, in write order.
    /// </summary>
    private static List<(int Target, TimeSpan At)> LastPortMessages(Bench bench, int channelCount)
        => bench.Writes()
            .Select(w => (Target: LastPortTarget(w.Message, channelCount), w.At))
            .Where(t => t.Target.HasValue)
            .Select(t => (t.Target!.Value, t.At))
            .ToList();

    /// <summary>
    /// Waits until the number of last-port position messages has reached the expected count.
    /// </summary>
    private static Task WaitForLastPortMessagesAsync(Bench bench, int count)
        => PumpUntilAsync(bench.Time, () => LastPortMessages(bench, 6).Count >= count, () => string.Join(" | ", bench.Writes().Select(w => $"{w.At.TotalMilliseconds}:{w.Message}")));

    /// <summary>
    /// True for the speed messages (T1E4) of the MKH6.0.
    /// </summary>
    private static bool IsSpeed(string message) => message.StartsWith("T1E4", StringComparison.Ordinal);

    /// <summary>
    /// Waits for the all-zero speed message that the output loop sends first (it is held back until the connect move
    /// is over) and lets the first position message of the loop finish (pre-telegram, 1 s answer limit, center).
    /// </summary>
    private static async Task WaitForInitialSpeedMessageAsync(Bench bench)
    {
        await PumpUntilAsync(bench.Time, () => bench.Writes().Any(w => IsSpeed(w.Message)));
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Like <see cref="WaitForInitialSpeedMessageAsync"/>, then starts and stops the motor on port A (30 %), which makes
    /// the hub reference of port F certainly unknown (every speed message resets it) and nothing runs any more.
    /// </summary>
    private static async Task SettleAsync(Bench bench)
    {
        await WaitForInitialSpeedMessageAsync(bench);

        const string Start = "T1E4026660000000000000000000000000W";
        bench.Device.SetOutput(0, 0.3f);
        await PumpUntilAsync(bench.Time, () => bench.Writes().Any(w => w.Message == Start));
        bench.Device.SetOutput(0, 0f);
        await PumpUntilAsync(bench.Time, () => bench.Writes().Count(w => w.Message == "T1E4000000000000000000000000000000W") >= 2);
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Connect_WithServoOnF_SendsPreTelegramThenTheBaseAngle_TwoHundredMillisecondsApart()
    {
        var bench = await ConnectAsync();

        var messages = LastPortMessages(bench, 6);

        // the hub reference is unknown after the connect: pre-telegram (-5 degrees), then the center (0)
        messages[0].Target.Should().Be(-FiveDegrees);
        messages[1].Target.Should().Be(0);
        (messages[1].At - messages[0].At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200));

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task InitialZeroSpeedMessage_WaitsUntilTheConnectMoveIsOver()
    {
        var bench = await ConnectAsync();
        await WaitForInitialSpeedMessageAsync(bench);

        var writes = bench.Writes();
        var zero = writes.First(w => IsSpeed(w.Message));

        // the write of the center target (after the pre-telegram) starts the connect move
        var centerWrite = writes.First(w => LastPortTarget(w.Message, 6) == 0);

        // the connect move has no known start, so it is estimated with the longest time (3 s)
        (zero.At - centerWrite.At).Should().BeGreaterThanOrEqualTo(MKControlPlusPositionRules.MaxFourDeferral);

        // sent exactly once, not lost and not repeated (servo hub with all-zero values has no periodic resend)
        writes.Count(w => IsSpeed(w.Message)).Should().Be(1);

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task TargetsAfterTheReferenceIsKnown_GetAPreTelegramOnlyIfNotHigher()
    {
        var bench = await ConnectAsync();
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;

        // the speed message made the reference unknown: pre-telegram + real target (45 degrees)
        bench.Device.SetOutput(5, 0.5f);
        await WaitForLastPortMessagesAsync(bench, before + 2);
        // higher (72 degrees): the real target alone
        bench.Device.SetOutput(5, 0.8f);
        await WaitForLastPortMessagesAsync(bench, before + 3);
        // lower (18 degrees): pre-telegram (13 degrees) + real target
        bench.Device.SetOutput(5, 0.2f);
        await WaitForLastPortMessagesAsync(bench, before + 5);
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(1));

        var targets = LastPortMessages(bench, 6).Skip(before).Select(m => m.Target).ToList();
        targets.Should().Equal(
            45 * UnitsPerDegree - FiveDegrees,
            45 * UnitsPerDegree,
            72 * UnitsPerDegree,
            18 * UnitsPerDegree - FiveDegrees,
            18 * UnitsPerDegree);

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task PositionMessages_AreAtLeastTwoHundredMillisecondsApart_EvenWithoutAnAnswer()
    {
        // the hub never answers: the pre-telegram waits for its answer for 1 s at most, then the real target follows
        var bench = await ConnectAsync(answer73: false);
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;

        bench.Device.SetOutput(5, 0.5f);
        await WaitForLastPortMessagesAsync(bench, before + 2);
        bench.Device.SetOutput(5, 0.9f);
        await WaitForLastPortMessagesAsync(bench, before + 3);

        var messages = LastPortMessages(bench, 6).Skip(before).ToList();
        for (int i = 1; i < messages.Count; i++)
        {
            (messages[i].At - messages[i - 1].At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200));
        }

        // without the answer the real target waits for the 1 s limit
        (messages[1].At - messages[0].At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task SpeedMessageOfAnotherPort_WaitsForARunningMove_AndIsNotLost()
    {
        var bench = await ConnectAsync();
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;

        // move the servo far (center 0 -> 45 degrees), then start the motor on port A
        bench.Device.SetOutput(5, 0.5f);
        await WaitForLastPortMessagesAsync(bench, before + 2);
        var realWrite = LastPortMessages(bench, 6).Last().At;
        bench.Device.SetOutput(0, 0.6f);

        await PumpUntilAsync(bench.Time, () => bench.Writes().Any(w => w.Message == "T1E404CCC0000000000000000000000000W"));
        var speed = bench.Writes().First(w => w.Message == "T1E404CCC0000000000000000000000000W");

        // not before the estimated end of the move (distance from the last target 0)
        var estimate = MKControlPlusPositionRules.EstimateMoveDuration(45 * UnitsPerDegree, UnitsPerDegree, 0.625f);
        (speed.At - realWrite).Should().BeGreaterThanOrEqualTo(estimate);

        // and exactly once
        bench.Writes().Count(w => w.Message == "T1E404CCC0000000000000000000000000W").Should().Be(1);

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task DeferredSpeedMessage_StopRequestedDuringTheDeferral_NeverSendsTheStaleValue()
    {
        var bench = await ConnectAsync();
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;
        var speedsBefore = bench.Writes().Count(w => IsSpeed(w.Message));

        // a servo move starts, so the speed message of port A is held back (up to 3 s)
        bench.Device.SetOutput(5, 0.5f);
        await WaitForLastPortMessagesAsync(bench, before + 2);

        // port A runs at 50 % (0x3FFF) and is stopped again within the deferral window (like a 500 ms lease).
        // The group has used up the send attempts of the 0.5 by now and does not hand out the 0 (equals the
        // committed values), so only a refresh from the newest values can find the stop.
        bench.Device.SetOutput(0, 0.5f);
        await PumpForAsync(bench.Time, TimeSpan.FromMilliseconds(500));
        bench.Device.SetOutput(0, 0f);

        // long after the deferral ended (3 s) and after the periodic resend interval
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(6));

        // the stale 0.5 was never sent and the hub is not told to run port A
        var speeds = bench.Writes().Where(w => IsSpeed(w.Message)).Skip(speedsBefore).ToList();
        speeds.Should().NotContain(w => w.Message.StartsWith("T1E403FFF", StringComparison.Ordinal), "the stop superseded the value");

        // the hub never got the 0.5 and the committed values are already 0, so no motor is told to run
        speeds.Where(w => w.Message != "T1E4000000000000000000000000000000W").Should().BeEmpty("a speed message after the stop may only carry the stop");

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task DeferredSpeedMessage_ChangedDuringTheDeferral_SendsTheNewestValueOnce()
    {
        var bench = await ConnectAsync();
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;

        bench.Device.SetOutput(5, 0.5f);
        await WaitForLastPortMessagesAsync(bench, before + 2);

        // 0.5 (0x3FFF), then 0.6 (0x4CCC) while the message is held back
        bench.Device.SetOutput(0, 0.5f);
        await PumpForAsync(bench.Time, TimeSpan.FromMilliseconds(300));
        bench.Device.SetOutput(0, 0.6f);
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(6));

        var speeds = bench.Writes().Where(w => IsSpeed(w.Message)).ToList();
        speeds.Should().NotContain(w => w.Message.StartsWith("T1E403FFF", StringComparison.Ordinal));
        speeds.Count(w => w.Message.StartsWith("T1E404CCC", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(1);
        speeds.Last().Message.Should().StartWith("T1E404CCC", "the newest value is the last one on the hub");

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task DeferredSpeedMessage_AbandonedInAnEarlierMove_DoesNotShortenTheDeferralOfTheNextMove()
    {
        // bench finding C: F -60 degrees is reached, then F +30 (no pre-telegram, the 73 comes at once), and the motor
        // value 0.5 requested 200 ms after the position message (500 ms lease) was sent 9 ms after the 73 instead of
        // after the move estimate, because the abandoned deferral of the FIRST move (lease ended inside it) was still
        // counted and the 3 s limit looked used up.
        var bench = await ConnectAsync();
        await SettleAsync(bench);

        // first move: servo to -60 degrees, motor A 0.5 for 500 ms inside the deferral, the group then hands out 0
        var before = LastPortMessages(bench, 6).Count;
        bench.Device.SetOutput(5, -60f / 90f);
        await WaitForLastPortMessagesAsync(bench, before + 1);
        await PumpForAsync(bench.Time, TimeSpan.FromMilliseconds(200));
        bench.Device.SetOutput(0, 0.5f);
        await PumpForAsync(bench.Time, TimeSpan.FromMilliseconds(500));
        bench.Device.SetOutput(0, 0f);

        // the move is over (estimate about 2.7 s) and more than 3 s passed since the first deferral
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(6));

        // second move: servo to +30 degrees, the hub answers at once (answer73 of the bench)
        before = LastPortMessages(bench, 6).Count;
        var speedsBefore = bench.Writes().Count(w => IsSpeed(w.Message));
        bench.Device.SetOutput(5, 30f / 90f);
        await WaitForLastPortMessagesAsync(bench, before + 1);
        var realWrite = LastPortMessages(bench, 6).Last().At;
        await PumpForAsync(bench.Time, TimeSpan.FromMilliseconds(200));
        bench.Device.SetOutput(0, 0.5f);
        await PumpForAsync(bench.Time, TimeSpan.FromMilliseconds(500));
        bench.Device.SetOutput(0, 0f);
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(6));

        // no speed message carries the 0.5 (it was stopped inside the deferral: the stale value is never sent) and
        // no speed message at all cancels the move before its estimated end (Finding A still holds)
        var speeds = bench.Writes().Where(w => IsSpeed(w.Message)).Skip(speedsBefore).ToList();
        speeds.Should().NotContain(w => w.Message.StartsWith("T1E403FFF", StringComparison.Ordinal));
        var estimate = MKControlPlusPositionRules.EstimateMoveDuration(90 * UnitsPerDegree, UnitsPerDegree, 0.625f);
        speeds.Should().NotContain(w => w.At - realWrite < estimate, "a speed message must not cancel the running move");

        await bench.Device.DisconnectAsync();
    }

    /// <summary>
    /// Speed field (4 hex digits) of the last port in a position message of the MKH6.0.
    /// </summary>
    private static string LastPortSpeedField(string message) => message.Substring(4 + 5 * 12, 4);

    [Theory]
    [InlineData(0.5f, "FFFF")]
    [InlineData(-0.5f, "7FFF")]
    public async Task PreTelegram_HasFullSpeedOnPortF_RealTelegramKeepsTheConfiguredSpeed(float output, string expectedPreSpeed)
    {
        var bench = await ConnectAsync();
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;

        // the reference is unknown after the speed messages: a target in either direction gets a pre-telegram
        // (the sign of the direction bit follows the sign of the PRE target, which is 5 degrees below the target)
        bench.Device.SetOutput(5, output);
        await WaitForLastPortMessagesAsync(bench, before + 2);

        var messages = bench.Writes().Where(w => LastPortTarget(w.Message, 6).HasValue).Skip(before).Take(2).ToList();
        LastPortSpeedField(messages[0].Message).Should().Be(expectedPreSpeed, "the pre-telegram runs at full speed magnitude");
        LastPortSpeedField(messages[1].Message).Should().NotBe(expectedPreSpeed, "the real target keeps the configured move speed");

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task RealTarget_IsAtLeastFiveHundredMillisecondsAfterThePreTelegram_EvenWithAnEarlyAnswer()
    {
        // the hub answers every position message at once (like an answer from another port, long before the pre-telegram is processed)
        var bench = await ConnectAsync(answer73: true);
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;

        bench.Device.SetOutput(5, -0.5f);
        await WaitForLastPortMessagesAsync(bench, before + 2);

        var messages = LastPortMessages(bench, 6).Skip(before).ToList();
        messages[0].Target.Should().Be(-45 * UnitsPerDegree - FiveDegrees);
        (messages[1].At - messages[0].At).Should().BeGreaterThanOrEqualTo(MKControlPlusPositionRules.PreTelegramGap);

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task DeferredSpeedMessage_WriteFailsWhileItIsPending_ThenStop_NeverSendsTheStaleValue()
    {
        // every speed message is refused by the platform while the flag is set (like Android while busy)
        var refuse = false;
        var bench = await ConnectAsync(refusePacket: data => Volatile.Read(ref refuse) && System.Text.Encoding.ASCII.GetString(data).StartsWith("T1E4", StringComparison.Ordinal));
        await SettleAsync(bench);
        var before = LastPortMessages(bench, 6).Count;
        var speedsBefore = bench.Writes().Count(w => IsSpeed(w.Message));

        // a servo move holds back the speed message of port A, whose writes then fail
        bench.Device.SetOutput(5, 0.5f);
        await WaitForLastPortMessagesAsync(bench, before + 2);
        Volatile.Write(ref refuse, true);
        bench.Device.SetOutput(0, 0.5f);

        // long enough for the deferral to end and the failed writes to happen (the value is still pending)
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(5));

        // the stop supersedes the pending value, the link works again
        bench.Device.SetOutput(0, 0f);
        Volatile.Write(ref refuse, false);
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(8));

        // A write that was already in flight when the stop was issued can still succeed (it cannot be recalled), so the
        // stale value may legitimately appear BEFORE the stop message. What matters: whatever is sent after the last
        // stale value is exactly the stop, so the hub never keeps running port A.
        const string stopMessage = "T1E4000000000000000000000000000000W";
        var speeds = bench.Writes().Where(w => IsSpeed(w.Message)).Skip(speedsBefore).Select(w => w.Message).ToList();
        var lastStale = speeds.FindLastIndex(m => m.StartsWith("T1E403FFF", StringComparison.Ordinal));
        var afterStale = speeds.Skip(lastStale + 1).ToList();
        afterStale.Should().NotContain(m => m != stopMessage, "a speed message after the stop may only carry the stop");
        if (lastStale >= 0)
        {
            afterStale.Should().NotBeEmpty("a stale value that slipped through before the stop must be followed by the stop");
        }

        await bench.Device.DisconnectAsync();
    }

    [Fact]
    public async Task Mkh4_KeepsTheOldSequence_NoPreTelegram_NoDeferral()
    {
        var bench = await ConnectAsync(isMkh6: false, answer73: true);

        // The clock is frozen from here on: a speed message that is held back until a move estimate expires would never
        // appear. The output loop (real time) sends its zero speed message and its first position message at once.
        var watch = Stopwatch.StartNew();
        while ((!bench.Writes().Any(w => w.Message.StartsWith("T144", StringComparison.Ordinal))
                || bench.Writes().Count(w => w.Message.StartsWith("T303", StringComparison.Ordinal)) < 2)
               && watch.Elapsed < WaitLimit)
        {
            await Task.Delay(5, TestToken);
        }

        // the connect move is one single position message to the center.
        var positions = bench.Writes().Where(w => w.Message.StartsWith("T303", StringComparison.Ordinal)).ToList();
        positions.Should().HaveCount(2, "the connect move and the first message of the output loop");
        positions.Select(p => LastPortTarget(p.Message, 4)).Should().OnlyContain(t => t == 0, "no pre-telegram below the center");

        // targets on the last port: lower and lower, each is sent exactly once, directly
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(1));
        var before = bench.Writes().Count(w => w.Message.StartsWith("T303", StringComparison.Ordinal));
        bench.Device.SetOutput(3, 0.5f);
        await PumpUntilAsync(bench.Time, () => bench.Writes().Count(w => w.Message.StartsWith("T303", StringComparison.Ordinal)) >= before + 1);
        bench.Device.SetOutput(3, -0.5f);
        await PumpUntilAsync(bench.Time, () => bench.Writes().Count(w => w.Message.StartsWith("T303", StringComparison.Ordinal)) >= before + 2);
        await PumpForAsync(bench.Time, TimeSpan.FromSeconds(1));

        var targets = bench.Writes()
            .Select(w => LastPortTarget(w.Message, 4))
            .Where(t => t.HasValue)
            .Select(t => t!.Value)
            .TakeLast(2)
            .ToList();
        targets.Should().Equal(45 * UnitsPerDegree, -45 * UnitsPerDegree);
        bench.Writes().Count(w => w.Message.StartsWith("T303", StringComparison.Ordinal)).Should().Be(before + 2);

        await bench.Device.DisconnectAsync();
    }
}
