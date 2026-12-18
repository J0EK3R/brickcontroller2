// Tests of the MKH4.0 keep-alive (T00CW): it is sent about once per second while connected, with and without
// output processing, by exactly one source, and it stops with the disconnect. A scripted fake BLE stack and a
// manual clock are used, so the tests contain no wall-clock assertions.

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
/// Keep-alive behaviour of <see cref="MKH4"/>.
/// </summary>
public class MKH4KeepAliveTests
{
    /// <summary>
    /// The keep-alive request as it is written to the module.
    /// </summary>
    private const string KeepAlive = "T00CW";

    /// <summary>
    /// Real time a test waits for something before it fails.
    /// </summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// A device with a healthy fake link and a manual clock.
    /// </summary>
    private sealed class Rig
    {
        public Rig()
        {
            Hub = new FakeMkh4Hub(_ => new FakeLinkScript());
            Device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), Hub, Time);
            Hub.StateProbe = () => Device.DeviceState;
        }

        public ManualTimeProvider Time { get; } = new();

        public FakeMkh4Hub Hub { get; }

        public MKH4 Device { get; }

        /// <summary>
        /// Number of keep-alive requests written to the first link so far.
        /// </summary>
        public int KeepAlives => Hub.Links[0].Writes.Count(w => w == KeepAlive);

        /// <summary>
        /// Connects and returns after the connect (clock moved in small steps while the setup sleeps).
        /// </summary>
        public async Task ConnectAsync(bool startOutput)
        {
            var task = Device.ConnectAsync(false, _ => { }, Array.Empty<ChannelConfiguration>(), startOutput, false, TestToken);
            var watch = Stopwatch.StartNew();
            while (!task.IsCompleted && watch.Elapsed < WaitLimit)
            {
                Time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(1, TestToken);
            }

            task.IsCompleted.Should().BeTrue();
            (await task).Should().Be(DeviceConnectionResult.Ok);
        }

        /// <summary>
        /// Moves the clock by one keep-alive interval and waits until the sleeping code has run, so that a
        /// keep-alive that is due has been written before the next step.
        /// </summary>
        public async Task TickAsync()
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(50, TestToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connected_SendsExactlyOneKeepAlivePerSecond(bool startOutput)
    {
        var rig = new Rig();
        await rig.ConnectAsync(startOutput);
        var before = rig.KeepAlives;

        for (int i = 0; i < 3; i++)
        {
            await rig.TickAsync();
        }

        // one source only: three seconds give three keep-alives, with and without output processing
        (rig.KeepAlives - before).Should().Be(3);
    }

    [Fact]
    public async Task AfterDisconnect_NoMoreKeepAlives()
    {
        var rig = new Rig();
        await rig.ConnectAsync(startOutput: false);
        await rig.TickAsync();

        await rig.Device.DisconnectAsync();
        var after = rig.KeepAlives;

        for (int i = 0; i < 3; i++)
        {
            await rig.TickAsync();
        }

        rig.KeepAlives.Should().Be(after);
    }

    [Fact]
    public async Task AfterLinkLoss_NoMoreKeepAlives()
    {
        var rig = new Rig();
        await rig.ConnectAsync(startOutput: false);
        await rig.TickAsync();

        rig.Hub.Links[0].LoseLink();
        await Task.Delay(100, TestToken); // the disconnect handling runs on a pool thread
        var after = rig.KeepAlives;

        for (int i = 0; i < 3; i++)
        {
            await rig.TickAsync();
        }

        rig.Device.DeviceState.Should().Be(DeviceState.Disconnected);
        rig.KeepAlives.Should().Be(after);
    }

    [Fact]
    public async Task DuringConnectRetries_NoKeepAliveIsSent()
    {
        // first attempt loses the link right away, the second one works
        var hub = new FakeMkh4Hub(i => i == 0 ? new FakeLinkScript { LoseOnConnect = true } : new FakeLinkScript());
        var time = new ManualTimeProvider();
        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), hub, time);

        var task = device.ConnectAsync(false, _ => { }, Array.Empty<ChannelConfiguration>(), false, false, TestToken);
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < WaitLimit)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestToken);
        }

        (await task).Should().Be(DeviceConnectionResult.Ok);
        hub.Links[0].Writes.Should().NotContain(KeepAlive, "the lost attempt never reached Connected");
        await device.DisconnectAsync();
    }
}
