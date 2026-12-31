// Tests that the port of the stick closes by itself after the last use while the mode is Off (task 242 follow-up, item 3).
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// With the mode Off nobody keeps the stick open: a connection that an explicit request opened (a status probe, the choice of the
/// stick, a reset, the reconnect after a flash) has to close again a few seconds after the last use, so other programs can use the port.
/// These tests run on the real clock of the connection (the idle delay is five seconds).
/// </summary>
public sealed class StickIdleCloseTests
{
    // The idle delay of the connection is 5 s; allow for a loaded machine.
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Waits until the connection reports the state, at most <see cref="CloseLimit"/>.
    /// </summary>
    private static async Task<bool> StateBecomesAsync(LinuxStickService service, string state)
    {
        var until = DateTime.UtcNow + CloseLimit;
        while (DateTime.UtcNow < until)
        {
            if (service.GetStatus().State == state)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return service.GetStatus().State == state;
    }

    [Fact]
    public async Task ExplicitConnectWithModeOffClosesAfterTheIdleTime()
    {
        using var rig = new StickRig();
        rig.Service.Mode.Should().Be(LinuxUsbAdvertiserMode.Off);

        (await rig.Service.EnsureConnectedAsync(forceProbe: true)).Should().BeTrue();
        rig.Service.GetStatus().State.Should().Be("connected");

        (await StateBecomesAsync(rig.Service, "idle")).Should().BeTrue("nobody uses the stick, so the port has to close");
    }

    [Fact]
    public async Task ReadingTheStatusNeverKeepsTheConnectionOpen()
    {
        using var rig = new StickRig();
        await rig.Service.EnsureConnectedAsync(forceProbe: true);

        // the web panel and the MCP status look at the stick every second: none of that may count as a use
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (DateTime.UtcNow < until && rig.Service.GetStatus().State == "connected")
        {
            rig.Service.GetStatus();
            rig.Service.ListSticks();
            await rig.Service.RefreshSticksAsync();
            await Task.Delay(200);
        }

        rig.Service.GetStatus().State.Should().Be("idle");
    }

    [Fact]
    public async Task ChoosingTheStickWithModeOffClosesTheConnectionAgain()
    {
        using var rig = new StickRig();

        await rig.Service.SetPreferredAsync(StickRig.FirstMac);

        (await StateBecomesAsync(rig.Service, "idle")).Should().BeTrue();
    }

    [Fact]
    public async Task TheStickIsFreeForOtherProgramsAfterTheIdleClose()
    {
        using var rig = new StickRig();
        await rig.Service.EnsureConnectedAsync(forceProbe: true);
        (await StateBecomesAsync(rig.Service, "idle")).Should().BeTrue();

        // the stick in use is no longer in use: it can be probed (opened) by someone else and an explicit call connects again
        rig.Service.IsInUse(rig.Service.ListSticks().Single()).Should().BeFalse();
        (await rig.Service.EnsureConnectedAsync(forceProbe: false)).Should().BeTrue();
    }

    [Fact]
    public async Task SwitchingFromAutoToOffReleasesTheStickAfterTheIdleTime()
    {
        using var rig = new StickRig();
        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        (await StickRig.UntilAsync(() => rig.Service.GetStatus().State == "connected")).Should().BeTrue();

        rig.Service.Mode = LinuxUsbAdvertiserMode.Off;

        (await StateBecomesAsync(rig.Service, "idle")).Should().BeTrue("with the mode Off the port closes a few seconds after the last use");
    }

    [Fact]
    public async Task ModeSetToOffInTheMiddleOfAPollStepStillReleasesTheStick()
    {
        using var rig = new StickRig();
        // the mode is Auto and the poll step is about to connect; while it looks at the sticks the mode goes to Off (an MCP call)
        rig.Preferences.Set(LinuxUsbAdvertiserModes.PreferenceKey, LinuxUsbAdvertiserMode.Auto);
        rig.OnNextStickLookup(() => rig.Preferences.Set(LinuxUsbAdvertiserModes.PreferenceKey, LinuxUsbAdvertiserMode.Off));

        await rig.Service.PollOnceAsync();

        rig.Service.GetStatus().State.Should().Be("connected");
        (await StateBecomesAsync(rig.Service, "idle")).Should().BeTrue("the poll arms the idle close at its end when the mode is Off by then");
    }

    [Fact]
    public async Task ASetInUseKeepsThePortOpenPastTheIdleTime()
    {
        using var rig = new StickRig();
        using var device = await StickRig.StartDeviceAsync(rig.Service);
        await rig.Service.EnsureConnectedAsync(forceProbe: false);

        await Task.Delay(TimeSpan.FromSeconds(7));

        rig.Service.GetStatus().State.Should().Be("connected");
    }

    [Fact]
    public async Task ModeAutoKeepsThePortOpenPastTheIdleTime()
    {
        using var rig = new StickRig();
        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        (await StickRig.UntilAsync(() => rig.Service.GetStatus().State == "connected")).Should().BeTrue();

        await Task.Delay(TimeSpan.FromSeconds(7));

        rig.Service.GetStatus().State.Should().Be("connected", "the hot plug poll of the mode Auto keeps the stick open");
    }
}
