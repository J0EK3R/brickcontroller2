// Tests of the stick service: mode, selection, device sets, tuning, statistics, test advertisements, hot plug.
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class LinuxStickServiceTests
{
    [Fact]
    public void DefaultModeIsOffAndTheStickIsNotTouched()
    {
        using var rig = new StickRig();

        rig.Service.Mode.Should().Be(LinuxUsbAdvertiserMode.Off);
        rig.Service.Start();
        rig.Locator.Created.Should().BeEmpty("with the mode Off no port is opened");
        rig.Locator.ListCalls.Should().Be(0);
    }

    [Fact]
    public void ModeIsStoredAndSurvivesARestart()
    {
        using var rig = new StickRig();

        rig.Service.Mode = LinuxUsbAdvertiserMode.Only;

        rig.Restart().Mode.Should().Be(LinuxUsbAdvertiserMode.Only);
    }

    [Theory]
    [InlineData("off", true, LinuxUsbAdvertiserMode.Off)]
    [InlineData("Auto", true, LinuxUsbAdvertiserMode.Auto)]
    [InlineData(" ONLY ", true, LinuxUsbAdvertiserMode.Only)]
    [InlineData("both", false, LinuxUsbAdvertiserMode.Off)]
    [InlineData("7", false, LinuxUsbAdvertiserMode.Off)]
    [InlineData(null, false, LinuxUsbAdvertiserMode.Off)]
    public void ModeNamesAreParsed(string? text, bool ok, LinuxUsbAdvertiserMode expected)
    {
        LinuxUsbAdvertiserModes.TryParse(text, out var mode).Should().Be(ok);
        mode.Should().Be(expected);
    }

    [Fact]
    public async Task DeviceAdvertisesOnItsOwnSetWithMappedParameters()
    {
        using var rig = new StickRig();
        var device = await StickRig.StartDeviceAsync(rig.Service);

        var set = rig.Stick!.Sets.Single();
        set.Value.Interval.Should().Be(32);                  // AdvertisingInterval.Min = 20 ms
        set.Value.Tx.Should().Be(127);                       // TxPowerLevel.Max
        set.Value.Flags.Should().Be(0);                      // no AD flags field (unknown telegram = whitened kind, data at PDU byte 12), ADV_IND
        set.Value.Data.Should().Equal(1, 2, 3);

        await device.UpdateAdvertisedDataAsync(0xFF00, [4, 5]);
        rig.Stick.Sets.Single().Value.Data.Should().Equal(4, 5);

        await device.StopAdvertiseAsync();
        rig.Stick.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task EachDeviceGetsAnotherSetAndDisposeFreesIt()
    {
        using var rig = new StickRig();
        var a = await StickRig.StartDeviceAsync(rig.Service);
        var b = await StickRig.StartDeviceAsync(rig.Service);

        rig.Service.GetStatus().Sets.Select(s => s.SetId).Should().Equal(0, 1);
        a.Dispose();

        (await StickRig.UntilAsync(() => rig.Service.GetStatus().Sets.Count == 1)).Should().BeTrue();
        rig.Service.GetStatus().Sets.Single().SetId.Should().Be(1);
        b.Dispose();
    }

    [Fact]
    public async Task WhenAllSetsAreInUseNoDeviceIsCreated()
    {
        using var rig = new StickRig(maxSets: 2);
        await StickRig.StartDeviceAsync(rig.Service);
        await StickRig.StartDeviceAsync(rig.Service);

        rig.Service.TryCreateAdvertiserDevice().Should().BeNull();
    }

    [Fact]
    public void WithoutAStickNoDeviceIsCreated()
    {
        using var rig = new StickRig(plugged: false);

        rig.Service.TryCreateAdvertiserDevice().Should().BeNull();
        rig.Service.GetStatus().State.Should().Be("not_found");
    }

    [Fact]
    public async Task TuningReplacesIntervalAndTxPowerAtTheNextStart()
    {
        using var rig = new StickRig();
        rig.Service.SetTuning(new StickTuning(IntervalUnits: 64, TxPowerDbm: -6), persist: false).Should().BeNull();

        await StickRig.StartDeviceAsync(rig.Service);

        var set = rig.Stick!.Sets.Single().Value;
        set.Interval.Should().Be(64);
        set.Tx.Should().Be(-6);
    }

    [Fact]
    public async Task RestartAppliesNewTuningToRunningSets()
    {
        using var rig = new StickRig();
        await StickRig.StartDeviceAsync(rig.Service);

        rig.Service.SetTuning(new StickTuning(IntervalUnits: 100), persist: false);
        (await rig.Service.RestartDevicesAsync()).Should().Be(1);

        rig.Stick!.Sets.Single().Value.Interval.Should().Be(100);
    }

    [Fact]
    public async Task TuningOutsideTheLimitsOfTheStickIsRefused()
    {
        using var rig = new StickRig();
        await rig.Service.EnsureConnectedAsync(true);

        rig.Service.SetTuning(new StickTuning(IntervalUnits: 5), persist: false).Should().Contain("between 32 and 16384");
        rig.Service.Tuning.IntervalUnits.Should().BeNull();
    }

    [Fact]
    public void PersistedTuningSurvivesARestart()
    {
        using var rig = new StickRig();
        rig.Service.SetTuning(new StickTuning(IntervalUnits: 80, TxPowerDbm: 3), persist: true);

        rig.Restart().Tuning.Should().Be(new StickTuning(80, 3));
    }

    [Fact]
    public async Task RoundTripsAreCounted()
    {
        using var rig = new StickRig();
        var device = await StickRig.StartDeviceAsync(rig.Service);
        await device.UpdateAdvertisedDataAsync(0xFF00, [9]);

        var stats = rig.Service.Statistics.Snapshot();

        stats.StartCalls.Should().Be(1);
        stats.UpdateCalls.Should().Be(1);
        stats.RoundTripMs.Count.Should().Be(2);
        rig.Service.Statistics.Snapshot(reset: true);
        rig.Service.Statistics.Snapshot().StartCalls.Should().Be(0);
    }

    [Fact]
    public async Task SampleReadsTheStatusOfTheStick()
    {
        using var rig = new StickRig();
        await StickRig.StartDeviceAsync(rig.Service);

        var sample = await rig.Service.SampleAsync();

        sample.Should().NotBeNull();
        sample!.ActiveMask.Should().Be(1);
        sample.Advertising.Should().BeTrue();
    }

    [Fact]
    public async Task StatusDescribesTheStick()
    {
        using var rig = new StickRig();
        await StickRig.StartDeviceAsync(rig.Service);

        var status = rig.Service.GetStatus();

        status.State.Should().Be("connected");
        status.Port.Should().Be("/dev/ttyACM1");
        status.Capabilities!.MaxSets.Should().Be(5);
        status.Protocol.Should().Be("1.1");
        status.Sets.Single().Owner.Should().Be("device");
        status.Candidates.Select(c => c.Port).Should().Equal("/dev/ttyACM1");
    }

    [Fact]
    public async Task TestAdvertiserStartsUpdatesAndStopsASetWithAllParameters()
    {
        using var rig = new StickRig();

        var start = await rig.Service.TestAdvertiser.StartAsync(new StickTestStart(0xFF00, [1, 2], IntervalUnits: 48, TxPowerDbm: 0, Pdu: 2, FlagsAd: false));

        start.SetId.Should().Be(0);
        start.AppliedTxPowerDbm.Should().Be(0);
        var set = rig.Stick!.Sets.Single().Value;
        set.Flags.Should().Be(0b100);                        // no flags field, ADV_NONCONN_IND
        set.Interval.Should().Be(48);

        var update = await rig.Service.TestAdvertiser.UpdateAsync(0, 0xFF00, [7]);
        update.ProcessingUs.Should().Be(0x37B);              // the fake answers 0x037B
        rig.Service.Statistics.Snapshot().ProcessingUs.Count.Should().Be(1);
        rig.Service.GetStatus().Sets.Single().Owner.Should().Be("test");

        await rig.Service.TestAdvertiser.StopAsync(0);
        rig.Stick.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task TestAdvertiserRefusesBadArguments()
    {
        using var rig = new StickRig();
        var advertiser = rig.Service.TestAdvertiser;

        (await Assert.ThrowsAsync<StickToolException>(() => advertiser.StartAsync(new StickTestStart(1, new byte[25])))).Code.Should().Be("invalid_argument");
        (await Assert.ThrowsAsync<StickToolException>(() => advertiser.StartAsync(new StickTestStart(1, [1], IntervalUnits: 1)))).Code.Should().Be("invalid_argument");
        (await Assert.ThrowsAsync<StickToolException>(() => advertiser.StartAsync(new StickTestStart(1, [1], Pdu: 3)))).Code.Should().Be("invalid_argument");
        (await Assert.ThrowsAsync<StickToolException>(() => advertiser.UpdateAsync(3, 1, [1]))).Code.Should().Be("not_running");
        rig.Stick!.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task TestAdvertiserNeedsAFreeSetAndAStick()
    {
        using var rig = new StickRig(maxSets: 1);
        await StickRig.StartDeviceAsync(rig.Service);

        (await Assert.ThrowsAsync<StickToolException>(() => rig.Service.TestAdvertiser.StartAsync(new StickTestStart(1, [1])))).Code.Should().Be("no_free_set");

        using var empty = new StickRig(plugged: false);
        (await Assert.ThrowsAsync<StickToolException>(() => empty.Service.TestAdvertiser.StartAsync(new StickTestStart(1, [1])))).Code.Should().Be("no_stick");
    }

    [Fact]
    public async Task TestSetStopsAfterItsDuration()
    {
        using var rig = new StickRig();

        await rig.Service.TestAdvertiser.StartAsync(new StickTestStart(1, [1], DurationMs: 100));

        (await StickRig.UntilAsync(() => rig.Stick!.Sets.Count == 0)).Should().BeTrue();
        rig.Service.GetStatus().Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task StopAllStopsOnlyTestSets()
    {
        using var rig = new StickRig();
        await StickRig.StartDeviceAsync(rig.Service);
        await rig.Service.TestAdvertiser.StartAsync(new StickTestStart(1, [1]));

        (await rig.Service.TestAdvertiser.StopAllAsync()).Should().Be(1);

        rig.Stick!.Sets.Should().ContainSingle(); // the device keeps its set
    }

    [Fact]
    public async Task ExplicitRequestConnectsEvenWithTheModeOff()
    {
        using var rig = new StickRig();

        (await rig.Service.EnsureConnectedAsync(forceProbe: true)).Should().BeTrue();

        rig.Service.GetStatus().State.Should().Be("connected");
        rig.Service.Mode.Should().Be(LinuxUsbAdvertiserMode.Off);
    }

    [Fact]
    public async Task HotPlugConnectsAfterTheStickAppears()
    {
        using var rig = new StickRig(plugged: false);
        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        await Task.Delay(100);
        rig.Service.GetStatus().State.Should().Be("not_found");

        rig.Plug();

        (await StickRig.UntilAsync(() => rig.Service.IsConnected)).Should().BeTrue();
    }

    [Fact]
    public async Task UnpluggedStickIsLostAndSetsResumeAfterReplug()
    {
        using var rig = new StickRig();
        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        (await StickRig.UntilAsync(() => rig.Service.IsConnected)).Should().BeTrue();
        await StickRig.StartDeviceAsync(rig.Service);

        rig.Unplug();
        (await StickRig.UntilAsync(() => rig.Service.GetStatus().State == "lost")).Should().BeTrue();

        var again = rig.Plug();
        (await StickRig.UntilAsync(() => again.Sets.Count == 1)).Should().BeTrue("the leased set is started again");
        rig.Service.Statistics.Snapshot().Losses.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ConnectionStaysOpenWhileTheModeIsNotOff()
    {
        using var rig = new StickRig();
        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        (await StickRig.UntilAsync(() => rig.Service.IsConnected)).Should().BeTrue();

        await Task.Delay(300);

        rig.Locator.Created.Should().ContainSingle();
        rig.Locator.Created[0].IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task ModeOffStopsThePoll()
    {
        using var rig = new StickRig(plugged: false);
        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        await Task.Delay(100);
        rig.Service.Mode = LinuxUsbAdvertiserMode.Off;
        await Task.Delay(60);
        var calls = rig.Locator.ListCalls;

        await Task.Delay(150);

        rig.Locator.ListCalls.Should().Be(calls);
    }

    [Fact]
    public async Task ShutdownStopsTheSetsOfTheHost()
    {
        using var rig = new StickRig();
        await StickRig.StartDeviceAsync(rig.Service);

        await rig.Service.ShutdownAsync();

        rig.Stick!.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task ReplacingTheConnectionRefusesWhileDevicesUseTheStick()
    {
        using var rig = new StickRig();
        await StickRig.StartDeviceAsync(rig.Service);

        var replace = () => rig.Service.ReplaceConnectionAsync();

        await replace.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ExclusiveUseKeepsEveryoneElseAway()
    {
        using var rig = new StickRig();
        using (rig.Service.BeginExclusive())
        {
            (await rig.Service.EnsureConnectedAsync(true)).Should().BeFalse();
            rig.Service.TryCreateAdvertiserDevice().Should().BeNull();
        }

        (await rig.Service.EnsureConnectedAsync(true)).Should().BeTrue();
    }
}

public sealed class UsbStickLifecycleServiceTests
{
    [Fact]
    public async Task HostStartBeginsThePollOnlyWhenTheModeIsNotOff()
    {
        using var rig = new StickRig();
        var lifecycle = new BrickController2.Host.UsbStickLifecycleService(rig.Service);

        await lifecycle.StartAsync(default);
        await Task.Delay(100);
        rig.Locator.ListCalls.Should().Be(0);

        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        (await StickRig.UntilAsync(() => rig.Service.IsConnected)).Should().BeTrue();
        await StickRig.StartDeviceAsync(rig.Service);

        await lifecycle.StopAsync(default);
        rig.Stick!.Sets.Should().BeEmpty("the host end stops what the host started on the stick");
    }
}
