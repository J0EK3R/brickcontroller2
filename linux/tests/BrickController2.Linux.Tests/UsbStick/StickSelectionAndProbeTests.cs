// Tests of the stick choice (preferred stick) and the probe of sticks that are not in use, on the rig with two fake sticks.
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class StickSelectionAndProbeTests : IDisposable
{
    private const string NewMac = "70:AF:09:DF:54:68";

    private readonly StickRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>
    /// A second stick on /dev/ttyACM0 (the lower tty number, like the new stick of the real host) with a firmware that does not answer.
    /// </summary>
    private BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick.FakeStickDevice SilentNewStick()
    {
        var device = _rig.PlugAt("/dev/ttyACM0", NewMac);
        device.Silent = true;
        return device;
    }

    private int OpenedCount(string port) => _rig.Locator.Created.Count(t => t.Name == port && t.WasOpened);

    [Fact]
    public async Task WithoutAPreferenceTheLowestMacIsTriedFirstAndTheOtherOneIsSkippedWhenItDoesNotAnswer()
    {
        SilentNewStick();

        (await _rig.Service.EnsureConnectedAsync(forceProbe: true)).Should().BeTrue();

        var status = _rig.Service.GetStatus();
        status.Port.Should().Be("/dev/ttyACM1");
        status.Choice.Should().Be(StickChoice.AutomaticMultiple);
        status.ChosenId.Should().Be(NewMac); // the lowest MAC is the "chosen" one, the connection fell through to the answering stick
        _rig.StickDirectory.Enumerated.First().Should().Be("/dev/ttyACM0");
    }

    [Fact]
    public async Task PreferredStickIsTheOnlyOneThatIsOpened()
    {
        var other = _rig.PlugAt("/dev/ttyACM0", NewMac); // answers like a BC2 stick as well

        await _rig.Service.SetPreferredAsync(StickRig.FirstMac.ToLowerInvariant());

        var status = _rig.Service.GetStatus();
        status.Port.Should().Be("/dev/ttyACM1");
        status.PreferredId.Should().Be(StickRig.FirstMac);
        status.Choice.Should().Be(StickChoice.Pinned);
        _rig.StickDirectory.Enumerated.Should().OnlyContain(p => p == "/dev/ttyACM1");
        OpenedCount("/dev/ttyACM0").Should().Be(0);
        other.HasSession.Should().BeFalse();
        _rig.Preferences.Get("UsbStickPreferredId", string.Empty).Should().Be(StickRig.FirstMac);
    }

    [Fact]
    public async Task PreferredStickThatIsNotPluggedInMeansNoStickAtAll()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);
        await _rig.Service.SetPreferredAsync("11:22:33:44:55:66");

        var status = _rig.Service.GetStatus();

        status.State.Should().Be("not_found");
        status.Choice.Should().Be(StickChoice.PinnedMissing);
        _rig.Service.TryCreateAdvertiserDevice().Should().BeNull();
        OpenedCount("/dev/ttyACM0").Should().Be(0);
        OpenedCount("/dev/ttyACM1").Should().Be(0);
    }

    [Fact]
    public async Task ChoiceSurvivesARestartAndCanBeCleared()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);
        await _rig.Service.SetPreferredAsync(NewMac);

        var restarted = _rig.Restart();

        restarted.PreferredId.Should().Be(NewMac);
        await restarted.SetPreferredAsync(null);
        restarted.PreferredId.Should().BeNull();
        _rig.Preferences.Get("UsbStickPreferredId", "x").Should().BeEmpty();
    }

    [Fact]
    public async Task ChangingTheChoiceIsRefusedWhileDevicesAdvertise()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);
        await StickRig.StartDeviceAsync(_rig.Service);

        var act = () => _rig.Service.SetPreferredAsync(NewMac);

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sets_in_use");
        _rig.Service.PreferredId.Should().BeNull();
    }

    [Theory]
    [InlineData("usb-Espressif-by-id")]
    [InlineData("70:AF")]
    public async Task OnlyAMacCanBeChosen(string text)
    {
        var act = () => _rig.Service.SetPreferredAsync(text);

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task RefreshNeverOpensThePortOfTheConnectedStickAgain()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac);
        var openedBefore = OpenedCount("/dev/ttyACM1");

        await _rig.Service.RefreshSticksAsync();

        OpenedCount("/dev/ttyACM1").Should().Be(openedBefore, "the in-use port is described from the open connection");
        var sticks = _rig.Service.GetStatus().Sticks!;
        sticks.Single(s => s.Mac == StickRig.FirstMac).State.Should().Be(StickCandidateState.InUse);
        sticks.Single(s => s.Mac == StickRig.FirstMac).Firmware.Should().NotBeNull();
        var probed = sticks.Single(s => s.Mac == NewMac);
        probed.State.Should().Be(StickCandidateState.Bc2Firmware);
        probed.Firmware.Should().NotBeNull();
        probed.Protocol.Should().NotBeNull();
        _rig.Service.GetStatus().Port.Should().Be("/dev/ttyACM1"); // the connection of the host was not disturbed
    }

    [Fact]
    public async Task TheKnownStateOfAStickSurvivesTheEndOfTheConnectionThatToldIt()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac); // the first stick is in use, nobody has read the status yet
        await _rig.Service.RefreshSticksAsync();                 // the other one was asked

        await _rig.Service.ReplaceConnectionAsync();             // the connection ends (idle close, a flash, another choice)

        var sticks = _rig.Service.GetStatus().Sticks!;
        var first = sticks.Single(s => s.Mac == StickRig.FirstMac);
        first.State.Should().Be(StickCandidateState.Bc2Firmware, "its firmware was known a moment ago, not 'not checked yet'");
        first.Firmware.Should().NotBeNull();
        first.Protocol.Should().NotBeNull();
        sticks.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Bc2Firmware);
    }

    [Fact]
    public async Task AStickThatWasUnpluggedOrReplacedIsNotRemembered()
    {
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac);
        await _rig.Service.ReplaceConnectionAsync();
        _rig.Service.GetStatus().Sticks!.Single().State.Should().Be(StickCandidateState.Bc2Firmware);

        _rig.Locator.Ports.Remove("/dev/ttyACM1");
        _rig.Service.GetStatus().Sticks!.Should().BeEmpty("it is unplugged");

        _rig.PlugAt("/dev/ttyACM1", StickRig.FirstMac);
        _rig.Service.GetStatus().Sticks!.Single().State.Should().Be(StickCandidateState.Unknown, "a stick that is plugged in again is asked again");

        _rig.Locator.Ports.Remove("/dev/ttyACM1");
        _rig.PlugAt("/dev/ttyACM1", NewMac);
        _rig.Service.GetStatus().Sticks!.Single().State.Should().Be(StickCandidateState.Unknown, "another stick on the same port does not inherit the answer");
    }

    [Fact]
    public async Task SticksAreUnknownUntilTheyAreProbed()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);

        _rig.Service.GetStatus().Sticks!.Should().OnlyContain(s => s.State == StickCandidateState.Unknown);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task SilentStickIsNoAnswerAndAClosedPortIsBusy()
    {
        SilentNewStick();
        await _rig.Service.RefreshSticksAsync();
        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.NoAnswer);

        _rig.StickDirectory.BusyPorts.Add("/dev/ttyACM0");
        await _rig.Service.RefreshSticksAsync();

        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Busy);
    }

    [Fact]
    public async Task StickWithAnotherProtocolMajorIsIncompatible()
    {
        var device = _rig.PlugAt("/dev/ttyACM0", NewMac);
        device.AcceptedMajor = 7;

        await _rig.Service.RefreshSticksAsync();

        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Incompatible);
    }

    [Fact]
    public async Task ReservedStickIsShownAsFlashingAndNotProbed()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);
        var candidate = _rig.Service.ListSticks().Single(c => c.Serial == NewMac);

        using (_rig.Service.ReserveStick(candidate))
        {
            await _rig.Service.RefreshSticksAsync();

            _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Flashing);
            OpenedCount("/dev/ttyACM0").Should().Be(0);
            _rig.Service.ListSticks().Should().HaveCount(2);
        }

        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Unknown);
    }

    [Fact]
    public async Task ParallelRefreshesGiveTheSameAnswer()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac);

        await Task.WhenAll(_rig.Service.RefreshSticksAsync(), _rig.Service.RefreshSticksAsync(), _rig.Service.RefreshSticksAsync());

        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Bc2Firmware);
    }

    [Fact]
    public async Task ForgottenSticksAreAskedAgainAfterAReplug()
    {
        var device = _rig.PlugAt("/dev/ttyACM0", NewMac);
        device.Silent = true;
        await _rig.Service.RefreshSticksAsync();
        _rig.Locator.Ports.Remove("/dev/ttyACM0");
        await _rig.Service.RefreshSticksAsync();

        _rig.PlugAt("/dev/ttyACM0", NewMac);

        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Unknown);
    }
}
