// Tests of the failure handling of the output loop of the Control Plus hubs (MKControlPlusBase), found with the
// MKH6.0 on Android: the second packet of a 35-character message was refused by the platform, the requested
// speed was lost after a few attempts and the loop then sent the old values at the loop rate. A scripted fake
// BLE link refuses packets like Android does, the MKH6.0 (two packets per speed message) is the device under test.

using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Protocols;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Write failures of the output loop of <see cref="MKH6"/>.
/// </summary>
public class MKH6WriteFailureTests
{
    /// <summary>
    /// Speed message of port A at 0.6 as it is written to the module.
    /// </summary>
    private const string PortA06 = "T1E404CCC0000000000000000000000000W";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// True for a packet of a speed message (first packet "T1E4..." or its continuation, not setup requests).
    /// </summary>
    private static bool IsSpeedPacket(byte[] data)
    {
        var text = System.Text.Encoding.ASCII.GetString(data);
        return text.StartsWith("T1E4", StringComparison.Ordinal) || (!text.StartsWith('T') && text.Length > 1);
    }

    /// <summary>
    /// Connects a MKH6.0 with output processing to a fake link with the given script and waits for the first
    /// (all-zero) speed message, which is written before the script starts to refuse anything.
    /// </summary>
    private static async Task<(MKH6 Device, FakeMkh4Link Link)> ConnectAsync(FakeLinkScript script)
    {
        var hub = new FakeMkh4Hub(_ => script);
        var time = new ManualTimeProvider();
        var device = new MKH6("YX-0227X6", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, time);
        hub.StateProbe = () => device.DeviceState;

        var connect = device.ConnectAsync(false, _ => { }, Array.Empty<ChannelConfiguration>(), true, false, TestToken);
        var watch = Stopwatch.StartNew();
        while (!connect.IsCompleted && watch.Elapsed < WaitLimit)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestToken);
        }

        (await connect).Should().Be(DeviceConnectionResult.Ok);
        await hub.Links[0].FirstSpeedMessage.WaitAsync(WaitLimit, TestToken);
        return (device, hub.Links[0]);
    }

    /// <summary>
    /// Waits (real time) until the link has written the message.
    /// </summary>
    private static async Task<bool> WaitForWriteAsync(FakeMkh4Link link, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!link.Writes.Contains(message) && watch.Elapsed < WaitLimit)
        {
            await Task.Delay(5, TestToken);
        }

        return link.Writes.Contains(message);
    }

    [Fact]
    public async Task RefusedSecondPacket_IsRepeatedSoNoMessageIsTorn()
    {
        // the platform refuses the first attempt of every continuation packet (busy), the repeat is accepted
        var refusedThisMessage = false;
        var script = new FakeLinkScript
        {
            RefusePacket = data =>
            {
                var text = System.Text.Encoding.ASCII.GetString(data);
                if (text.StartsWith('T'))
                {
                    refusedThisMessage = false;
                    return false;
                }

                if (!IsSpeedPacket(data) || refusedThisMessage)
                {
                    return false;
                }

                refusedThisMessage = true;
                return true;
            },
        };
        var (device, link) = await ConnectAsync(script);

        device.SetOutput(0, 0.6f);

        (await WaitForWriteAsync(link, PortA06)).Should().BeTrue("the requested value must arrive");

        // every first packet is directly followed by its continuation: no torn message
        var packets = link.Packets.Where(p => p.Length > 1).ToList();
        for (int i = 0; i < packets.Count; i++)
        {
            if (packets[i].StartsWith("T1E4", StringComparison.Ordinal) && !packets[i].EndsWith('W'))
            {
                (i + 1 < packets.Count && !packets[i + 1].StartsWith('T')).Should().BeTrue($"packet {i} must be completed");
            }
        }

        await device.DisconnectAsync();
    }

    [Fact]
    public async Task ManyFailedWrites_DoNotLoseTheRequestedValue()
    {
        // every speed packet is refused for 1.5 s after the value was requested (far more attempts than the
        // output group hands out a changed value), then the link works again
        var outage = Stopwatch.StartNew();
        var script = new FakeLinkScript
        {
            RefusePacket = data => IsSpeedPacket(data) && outage.IsRunning && outage.Elapsed < TimeSpan.FromSeconds(1.5),
        };
        outage.Reset();
        var (device, link) = await ConnectAsync(script);

        outage.Restart();
        device.SetOutput(0, 0.6f);

        (await WaitForWriteAsync(link, PortA06)).Should().BeTrue("the value must be sent after the link recovers");
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task WhileWritesFail_TheLoopDoesNotRetryAtTheLoopRate()
    {
        // the continuation packet is refused for the whole test (the first packet of every message is accepted),
        // so every attempt of the loop to start a message shows up as a "T1E4" packet
        var armed = false;
        var messageStarts = 0;
        var script = new FakeLinkScript
        {
            RefusePacket = data =>
            {
                var text = System.Text.Encoding.ASCII.GetString(data);
                if (text.StartsWith("T1E4", StringComparison.Ordinal))
                {
                    if (Volatile.Read(ref armed))
                    {
                        Interlocked.Increment(ref messageStarts);
                    }

                    return false;
                }

                return Volatile.Read(ref armed) && IsSpeedPacket(data);
            },
        };
        var (device, _) = await ConnectAsync(script);
        Volatile.Write(ref armed, true);
        device.SetOutput(0, 0.6f);

        await Task.Delay(2000, TestToken);

        // at the loop rate this would be about 200 message starts in 2 s, the pause after a failure keeps it far below
        Volatile.Read(ref messageStarts).Should().BeLessThan(60);
        await device.DisconnectAsync();
    }
}
