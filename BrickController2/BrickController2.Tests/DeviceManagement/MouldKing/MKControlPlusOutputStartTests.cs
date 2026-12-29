// Tests of the start of the output processing of the Control Plus hubs (MKControlPlusBase): a speed value or a servo
// target that is set right after the connect returned must reach the hub, a value from before the connect must not,
// and a stop that is refused by the link many times must still arrive. The start of the output loop is held back by
// a gate, so the tests are deterministic and need no timing. A scripted fake BLE link answers like the hub.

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
/// Output start behaviour of <see cref="MKControlPlusBase"/>.
/// </summary>
public class MKControlPlusOutputStartTests
{
    /// <summary>
    /// Speed message of port A at 0.6 with all other ports stopped (4 ports).
    /// </summary>
    private const string PortA06 = @"^T144.4CCC(.0000){3}W$";

    /// <summary>
    /// Speed message with all ports stopped (4 ports).
    /// </summary>
    private const string AllStopped = @"^T144(.0000){4}W$";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// A four port hub whose output loop only starts working when the test opens the gate. Everything else is the
    /// production code, so the window between "connect returned" and "loop is running" is held open on purpose.
    /// </summary>
    private sealed class GatedHub : MKControlPlusBase
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedHub(GatedHubArgs args)
            : base("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), args.Hub, 4, args.Time)
        {
        }

        public override DeviceType DeviceType => DeviceType.MKH4;

        /// <summary>
        /// Lets the output loop run.
        /// </summary>
        public void OpenGate() => _gate.TrySetResult();

        protected override async Task ProcessOutputsAsync(CancellationToken token)
        {
            await _gate.Task.WaitAsync(token).ConfigureAwait(false);
            await base.ProcessOutputsAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The arguments of the gated hub, bundled because the base constructor takes the fake BLE stack and the clock.
    /// </summary>
    private sealed record GatedHubArgs(FakeMkh4Hub Hub, ManualTimeProvider Time);

    /// <summary>
    /// The device under test with its fake link and clock.
    /// </summary>
    private sealed record Rig(GatedHub Device, FakeMkh4Hub Hub, ManualTimeProvider Time)
    {
        public FakeMkh4Link Link => Hub.Links[0];
    }

    /// <summary>
    /// Connects the gated hub. The output loop is not running when this returns, the gate is still closed.
    /// </summary>
    private static async Task<Rig> ConnectAsync(FakeLinkScript script, IEnumerable<ChannelConfiguration>? configs = null, Action<GatedHub>? beforeConnect = null)
    {
        var hub = new FakeMkh4Hub(_ => script);
        var time = new ManualTimeProvider();
        var device = new GatedHub(new GatedHubArgs(hub, time));
        hub.StateProbe = () => device.DeviceState;
        beforeConnect?.Invoke(device);

        var connect = device.ConnectAsync(false, _ => { }, configs ?? [], true, false, TestToken);
        var watch = Stopwatch.StartNew();
        while (!connect.IsCompleted && watch.Elapsed < WaitLimit)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestToken);
        }

        (await connect).Should().Be(DeviceConnectionResult.Ok);
        return new Rig(device, hub, time);
    }

    /// <summary>
    /// Waits (real time) until the predicate holds for the writes of the link.
    /// </summary>
    private static async Task<bool> WaitForAsync(FakeMkh4Link link, Func<IReadOnlyList<string>, bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate(link.Writes) && watch.Elapsed < WaitLimit)
        {
            await Task.Delay(5, TestToken);
        }

        return predicate(link.Writes);
    }

    /// <summary>
    /// Speed messages (T144) written so far, in order.
    /// </summary>
    private static List<string> SpeedMessages(FakeMkh4Link link)
        => link.Writes.Where(w => w.StartsWith("T144", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// Position messages (T303) written so far, in order.
    /// </summary>
    private static List<string> PositionMessages(FakeMkh4Link link)
        => link.Writes.Where(w => w.StartsWith("T303", StringComparison.Ordinal)).ToList();

    private static IEnumerable<ChannelConfiguration> ServoOnA(int baseAngle)
        => [new ChannelConfiguration { Channel = 0, ChannelOutputType = ChannelOutputType.ServoMotor, MaxServoAngle = 90, ServoBaseAngle = baseAngle }];

    [Fact]
    public async Task SpeedValueSetRightAfterConnect_IsTheFirstSpeedMessage()
    {
        var rig = await ConnectAsync(new FakeLinkScript());

        // the loop has not started: this is the window the value used to get lost in
        rig.Device.SetOutput(0, 0.6f);
        rig.Device.OpenGate();

        (await WaitForAsync(rig.Link, _ => SpeedMessages(rig.Link).Count > 0)).Should().BeTrue();
        SpeedMessages(rig.Link)[0].Should().MatchRegex(PortA06, "the requested value must not be wiped by the start of the loop");
        await rig.Device.DisconnectAsync();
    }

    [Fact]
    public async Task SpeedValueSetBeforeConnect_IsNotSent()
    {
        var rig = await ConnectAsync(new FakeLinkScript(), beforeConnect: device => device.SetOutput(0, 0.6f));

        rig.Device.OpenGate();

        (await WaitForAsync(rig.Link, _ => SpeedMessages(rig.Link).Count > 0)).Should().BeTrue();
        SpeedMessages(rig.Link)[0].Should().MatchRegex(AllStopped, "a value from before the connect is stale");
        await rig.Device.DisconnectAsync();
    }

    [Fact]
    public async Task ServoTargetSetRightAfterConnect_IsTheFirstPositionOfTheLoop()
    {
        var rig = await ConnectAsync(new FakeLinkScript(), ServoOnA(baseAngle: 5));
        var setupMoves = PositionMessages(rig.Link).Count;

        rig.Device.SetOutput(0, 1f);
        rig.Device.OpenGate();

        (await WaitForAsync(rig.Link, _ => PositionMessages(rig.Link).Count > setupMoves)).Should().BeTrue();

        // the move of the loop goes to the requested target (95 degrees) and not first to the center (5 degrees) of the setup
        var center = PositionMessages(rig.Link)[0];
        PositionMessages(rig.Link)[setupMoves].Should().NotBe(center);
        await rig.Device.DisconnectAsync();
    }

    [Fact]
    public async Task ServoWithoutTarget_GoesToTheCenterFirst()
    {
        var rig = await ConnectAsync(new FakeLinkScript(), ServoOnA(baseAngle: 5));
        var setupMoves = PositionMessages(rig.Link).Count;

        rig.Device.OpenGate();

        (await WaitForAsync(rig.Link, _ => PositionMessages(rig.Link).Count > setupMoves)).Should().BeTrue();

        // nothing was requested, so the loop holds the center that the setup moved to
        PositionMessages(rig.Link)[setupMoves].Should().Be(PositionMessages(rig.Link)[0]);
        await rig.Device.DisconnectAsync();
    }

    [Fact]
    public async Task ServoTargetSetBeforeConnect_IsNotSent()
    {
        var rig = await ConnectAsync(new FakeLinkScript(), ServoOnA(baseAngle: 5), device => device.SetOutput(0, 1f));
        var setupMoves = PositionMessages(rig.Link).Count;

        rig.Device.OpenGate();

        (await WaitForAsync(rig.Link, _ => PositionMessages(rig.Link).Count > setupMoves)).Should().BeTrue();
        PositionMessages(rig.Link)[setupMoves].Should().Be(PositionMessages(rig.Link)[0], "the center is held, the stale target is ignored");
        await rig.Device.DisconnectAsync();
    }

    [Fact]
    public async Task StopRefusedManyTimes_StillArrivesWhenTheLinkRecovers()
    {
        var refuse = false;
        var refusedSpeedPackets = 0;
        var script = new FakeLinkScript
        {
            RefusePacket = data =>
            {
                if (!Volatile.Read(ref refuse) || !System.Text.Encoding.ASCII.GetString(data).StartsWith("T144", StringComparison.Ordinal))
                {
                    return false;
                }

                Interlocked.Increment(ref refusedSpeedPackets);
                return true;
            },
        };
        var rig = await ConnectAsync(script);
        rig.Device.OpenGate();
        rig.Device.SetOutput(0, 0.6f);
        (await WaitForAsync(rig.Link, _ => SpeedMessages(rig.Link).Any(m => System.Text.RegularExpressions.Regex.IsMatch(m, PortA06)))).Should().BeTrue();

        // the link refuses every speed message while the stop is requested, far more often than the output group hands out a value
        Volatile.Write(ref refuse, true);
        rig.Device.SetOutput(0, 0f);
        var watch = Stopwatch.StartNew();
        while (Volatile.Read(ref refusedSpeedPackets) < 30 && watch.Elapsed < WaitLimit)
        {
            await Task.Delay(5, TestToken);
        }

        Volatile.Read(ref refusedSpeedPackets).Should().BeGreaterThanOrEqualTo(30);

        // the link recovers: the stop has to be the next speed message
        var before = SpeedMessages(rig.Link).Count;
        Volatile.Write(ref refuse, false);
        (await WaitForAsync(rig.Link, _ => SpeedMessages(rig.Link).Count > before)).Should().BeTrue();
        SpeedMessages(rig.Link)[before].Should().MatchRegex(AllStopped);
        await rig.Device.DisconnectAsync();
    }
}
