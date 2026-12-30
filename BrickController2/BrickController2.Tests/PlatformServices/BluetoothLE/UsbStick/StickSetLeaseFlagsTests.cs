// StickSetLeaseFlagsTests: pins the AD flags choice of SET_START (default = Windows layout, opt-out = PDU byte 12 layout).
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

/// <summary>
/// The lease asks the stick for the AD flags field by default (WinUI layout, data at PDU byte 15); a caller can opt out so the
/// data lands at PDU byte 12. The choice must survive a resume after the stick was plugged in again.
/// </summary>
public class StickSetLeaseFlagsTests
{
    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8];

    [Fact]
    public async Task Start_WithoutExplicitFlags_KeepsTheAdFlagsField()
    {
        using var h = new StickHarness();
        var lease = await h.ConnectAndLeaseAsync();

        await lease.StartAsync(32, 127, 0xFFF0, Payload);

        h.Stick!.Sets[0].Flags.Should().Be(StickProtocol.SetFlagsWithAdFlags, "WinUI behaviour must stay unchanged");
    }

    [Fact]
    public async Task Start_WithoutAdFlags_SendsFlagsZeroAndFullData()
    {
        using var h = new StickHarness();
        var lease = await h.ConnectAndLeaseAsync();
        var data = Enumerable.Range(1, 27).Select(i => (byte)i).ToArray();

        await lease.StartAsync(32, 127, 0xFFF0, data, adFlags: false);

        h.Stick!.Sets[0].Flags.Should().Be(StickProtocol.SetFlagsNoAdFlags);
        h.Stick.Sets[0].Data.Should().Equal(data);
    }

    [Fact]
    public async Task Resume_AfterReplug_KeepsTheChosenFlags()
    {
        using var h = new StickHarness();
        var lease = await h.ConnectAndLeaseAsync();
        await lease.StartAsync(32, 127, 0xFFF0, Payload, adFlags: false);

        h.Locator.Ports.Clear();
        h.Locator.Created.Last().Unplug();
        await h.PumpUntilAsync(() => h.Connection.Status.State == UsbStickState.Lost);
        var newStick = h.Plug("COM12");
        (await h.PumpUntilAsync(() => h.Connection.Status.State == UsbStickState.Connected)).Should().BeTrue();
        await h.PumpUntilAsync(() => newStick.Sets.ContainsKey(0));

        newStick.Sets[0].Flags.Should().Be(StickProtocol.SetFlagsNoAdFlags);
    }
}
