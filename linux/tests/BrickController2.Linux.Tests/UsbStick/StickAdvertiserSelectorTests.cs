// The mode matrix: Off / Auto / Only against a stick that is present, absent or full, seen through LinuxBluetoothLEService.
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
using System;
using System.Linq;
using Microsoft.Extensions.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class StickAdvertiserSelectorTests
{
    private sealed class KernelTransport : IAdvertisingTransport
    {
        public string Name => "kernel";
        public int MaxInstances => 3;
        public Task SetAsync(int instance, ushort manufacturerId, byte[] data, AdvertisingInterval interval, TxPowerLevel txPower) => Task.CompletedTask;
        public Task RemoveAsync(int instance) => Task.CompletedTask;
    }

    /// <summary>
    /// Asserts that a device is a kernel advertiser (counted by the stick, so it is wrapped) and gives access to the wrapper.
    /// </summary>
    private sealed class KernelAssertion
    {
        public static void Check(IBluetoothLEAdvertiserDevice? device)
        {
            device.Should().BeOfType<TrackedKernelAdvertiser>();
            ((TrackedKernelAdvertiser)device!).Inner.Should().BeOfType<LinuxAdvertiserDevice>();
        }
    }

    private static LinuxBluetoothLEService Service(StickRig? rig, LinuxUsbAdvertiserMode mode)
    {
        IStickAdvertiserSelector? selector = null;
        if (rig is not null)
        {
            rig.Service.Mode = mode;
            selector = new StickAdvertiserSelector(rig.Service, NullLogger<StickAdvertiserSelector>.Instance);
        }

        return new LinuxBluetoothLEService(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(new KernelTransport()),
            NullLogger<LinuxBluetoothLEService>.Instance, stick: selector);
    }

    [Fact]
    public void WithoutSelectorTheKernelIsUsedAsBefore()
    {
        Service(null, LinuxUsbAdvertiserMode.Off).CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxAdvertiserDevice>("no selector, nothing to count");
    }

    [Fact]
    public void OffUsesTheKernelAndNeverOpensThePort()
    {
        using var rig = new StickRig();

        KernelAssertion.Check(Service(rig, LinuxUsbAdvertiserMode.Off).CreateBluetoothLEAdvertiserDevice());

        rig.Locator.Created.Should().BeEmpty();
    }

    [Fact]
    public void AutoUsesTheStickWhenItIsThere()
    {
        using var rig = new StickRig();

        Service(rig, LinuxUsbAdvertiserMode.Auto).CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxStickAdvertiserDevice>();
    }

    [Fact]
    public void AutoFallsBackToTheKernelWithoutStick()
    {
        using var rig = new StickRig(plugged: false);

        KernelAssertion.Check(Service(rig, LinuxUsbAdvertiserMode.Auto).CreateBluetoothLEAdvertiserDevice());
    }

    [Fact]
    public async Task AutoFallsBackToTheKernelWhenAllSetsAreInUse()
    {
        using var rig = new StickRig(maxSets: 1);
        var service = Service(rig, LinuxUsbAdvertiserMode.Auto);
        await StickRig.StartDeviceAsync(rig.Service);

        KernelAssertion.Check(service.CreateBluetoothLEAdvertiserDevice());
    }

    [Fact]
    public void OnlyUsesTheStick()
    {
        using var rig = new StickRig();

        Service(rig, LinuxUsbAdvertiserMode.Only).CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxStickAdvertiserDevice>();
    }

    [Fact]
    public async Task OnlyNeverUsesTheKernel()
    {
        using var empty = new StickRig(plugged: false);
        var none = Service(empty, LinuxUsbAdvertiserMode.Only);
        none.CreateBluetoothLEAdvertiserDevice().Should().BeNull();
        (await none.IsBluetoothLEAdvertisingSupportedAsync()).Should().BeFalse();

        using var full = new StickRig(maxSets: 1);
        var service = Service(full, LinuxUsbAdvertiserMode.Only);
        await StickRig.StartDeviceAsync(full.Service);
        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();
    }

    [Fact]
    public async Task AdvertisingIsSupportedByTheStickAlone()
    {
        using var rig = new StickRig();
        var service = new LinuxBluetoothLEService(new FakeBlueZClient(), "hci0", () => Task.FromResult<IAdvertisingTransport?>(null),
            NullLogger<LinuxBluetoothLEService>.Instance, stick: new StickAdvertiserSelector(rig.Service, NullLogger<StickAdvertiserSelector>.Instance));
        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;

        (await service.IsBluetoothLEAdvertisingSupportedAsync()).Should().BeTrue();
    }

    private static (LinuxBluetoothLEService Service, RecordingLogger<StickAdvertiserSelector> SelectorLog, RecordingLogger<LinuxBluetoothLEService> ServiceLog)
        LoggedService(StickRig rig, LinuxUsbAdvertiserMode mode, bool kernelAvailable = true)
    {
        rig.Service.Mode = mode;
        var selectorLog = new RecordingLogger<StickAdvertiserSelector>();
        var serviceLog = new RecordingLogger<LinuxBluetoothLEService>();
        var service = new LinuxBluetoothLEService(new FakeBlueZClient(), "hci0",
            () => Task.FromResult<IAdvertisingTransport?>(kernelAvailable ? new KernelTransport() : null),
            serviceLog, stick: new StickAdvertiserSelector(rig.Service, selectorLog));
        return (service, selectorLog, serviceLog);
    }

    [Fact]
    public async Task OnlyWithAFullStickWarnsAndTheStatusShowsIt()
    {
        using var rig = new StickRig(maxSets: 2);
        var (service, selectorLog, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Only);
        await StickRig.StartDeviceAsync(rig.Service);
        await StickRig.StartDeviceAsync(rig.Service);

        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull("Only never falls back to the kernel");
        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull("the second attempt is refused as well");

        selectorLog.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("no free set") && e.Message.Contains("Only"));
        var status = rig.Service.GetStatus();
        status.Full.Should().BeTrue();
        status.SetsInUse.Should().Be(2);
        status.SetsTotal.Should().Be(2);
        status.DevicesWithoutSlot.Should().Be(2);
    }

    [Fact]
    public async Task AutoWithAFullStickWarnsAndUsesTheKernel()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, selectorLog, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Auto);
        await StickRig.StartDeviceAsync(rig.Service);

        KernelAssertion.Check(service.CreateBluetoothLEAdvertiserDevice());

        selectorLog.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("no free set") && e.Message.Contains("kernel"));
        rig.Service.GetStatus().DevicesWithoutSlot.Should().Be(1);
    }

    [Fact]
    public async Task AutoWithAFullStickAndNoKernelTransportReturnsNullAndWarns()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, _, serviceLog) = LoggedService(rig, LinuxUsbAdvertiserMode.Auto, kernelAvailable: false);
        await StickRig.StartDeviceAsync(rig.Service);

        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();

        serviceLog.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("No advertising transport"));
    }

    [Fact]
    public async Task ReleasingASetClearsTheFullState()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, _, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Only);
        var device = await StickRig.StartDeviceAsync(rig.Service);
        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();

        device.Dispose();
        await StickRig.UntilAsync(() => !rig.Service.GetStatus().Full);

        var status = rig.Service.GetStatus();
        status.Full.Should().BeFalse();
        status.DevicesWithoutSlot.Should().Be(0);
        service.CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxStickAdvertiserDevice>();
    }

    [Fact]
    public void AnAbsentStickIsNotReportedAsFull()
    {
        using var rig = new StickRig(plugged: false);
        var (service, selectorLog, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Only);

        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();

        rig.Service.GetStatus().Full.Should().BeFalse();
        selectorLog.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("not available"));
    }

    /// <summary>
    /// A clock the test moves by hand (the rate limit of the warnings reads it).
    /// </summary>
    private sealed class HandClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static (LinuxBluetoothLEService Service, RecordingLogger<StickAdvertiserSelector> Log) ClockedService(StickRig rig, LinuxUsbAdvertiserMode mode, HandClock clock, bool kernelAvailable = true)
    {
        rig.Service.Mode = mode;
        var log = new RecordingLogger<StickAdvertiserSelector>();
        var service = new LinuxBluetoothLEService(new FakeBlueZClient(), "hci0",
            () => Task.FromResult<IAdvertisingTransport?>(kernelAvailable ? new KernelTransport() : null),
            NullLogger<LinuxBluetoothLEService>.Instance, stick: new StickAdvertiserSelector(rig.Service, log, clock));
        return (service, log);
    }

    [Fact]
    public async Task TheWarningOfARetryLoopIsRateLimitedAndTheFirstOneIsKept()
    {
        using var rig = new StickRig(maxSets: 1);
        var clock = new HandClock();
        var (service, log) = ClockedService(rig, LinuxUsbAdvertiserMode.Only, clock);
        await StickRig.StartDeviceAsync(rig.Service);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();
            clock.Advance(TimeSpan.FromMilliseconds(200));
        }

        log.Entries.Where(e => e.Message.Contains("no free set")).Should().ContainSingle("five attempts within a second give one warning, the first");

        clock.Advance(TimeSpan.FromSeconds(6));
        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();

        var warnings = log.Entries.Where(e => e.Message.Contains("no free set")).ToList();
        warnings.Should().HaveCount(2, "a new warning follows after the interval");
        warnings[1].Message.Should().Contain("4 similar warning(s) left out");
    }

    [Fact]
    public async Task TheConnectAttemptKnowsOnlyItsOwnRefusalWithModeOnly()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, _, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Only);
        var held = await StickRig.StartDeviceAsync(rig.Service);

        using (var refused = StickConnectAttempt.Begin())
        {
            service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();
            refused.Refusal.Should().Be(StickRefusal.NoFreeSetOnly);
            refused.Reason.Should().Be(StickConnectAttempt.NoFreeSetOnlyText).And.Contain("Release a device").And.Contain("Auto");
        }

        // an unrelated attempt later has no reason, although the stick is still full (no leak from the older refusal)
        using var unrelated = StickConnectAttempt.Begin();
        unrelated.Refusal.Should().Be(StickRefusal.None);
        unrelated.Reason.Should().BeNull();
        held.Dispose();
    }

    [Fact]
    public async Task WithModeAutoAFullStickIsNoReasonWhenTheKernelTakesTheDevice()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, _, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Auto);
        await StickRig.StartDeviceAsync(rig.Service);

        using var attempt = StickConnectAttempt.Begin();
        service.CreateBluetoothLEAdvertiserDevice().Should().NotBeNull();

        attempt.Refusal.Should().Be(StickRefusal.None);
    }

    [Fact]
    public async Task WithModeAutoAFullStickAndNoKernelTransportIsTheReason()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, _, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Auto, kernelAvailable: false);
        await StickRig.StartDeviceAsync(rig.Service);

        using var attempt = StickConnectAttempt.Begin();
        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();

        attempt.Refusal.Should().Be(StickRefusal.NoFreeSetNoFallback);
        attempt.Reason.Should().Be(StickConnectAttempt.NoFreeSetNoFallbackText);
    }

    [Fact]
    public void AMissingStickIsNoStickReason()
    {
        using var rig = new StickRig(plugged: false);
        var (service, _, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Only);

        using var attempt = StickConnectAttempt.Begin();
        service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();

        attempt.Refusal.Should().Be(StickRefusal.None);
    }

    [Fact]
    public async Task ARefusalInAnotherFlowDoesNotReachThisAttempt()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, _, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Only);
        await StickRig.StartDeviceAsync(rig.Service);

        using var mine = StickConnectAttempt.Begin();
        await Task.Run(() =>
        {
            using var other = StickConnectAttempt.Begin();
            service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();
            other.Refusal.Should().Be(StickRefusal.NoFreeSetOnly);
        }, TestContext.Current.CancellationToken);

        mine.Refusal.Should().Be(StickRefusal.None);
    }

    [Fact]
    public async Task TheKernelCountFollowsConnectDisconnectModeChangeAndStickLoss()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, _, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Auto);
        var onStick = await StickRig.StartDeviceAsync(rig.Service);

        var first = service.CreateBluetoothLEAdvertiserDevice();
        var second = service.CreateBluetoothLEAdvertiserDevice();
        rig.Service.GetStatus().KernelAdvertisers.Should().Be(2, "two devices found the stick full");
        rig.Service.GetStatus().DevicesWithoutSlot.Should().Be(2);

        onStick.Dispose();
        await StickRig.UntilAsync(() => !rig.Service.GetStatus().Full);
        rig.Service.GetStatus().DevicesWithoutSlot.Should().Be(0, "the refusals start over when a set is freed");
        rig.Service.GetStatus().KernelAdvertisers.Should().Be(2, "the devices still run on the kernel: the count is live");

        rig.Service.Mode = LinuxUsbAdvertiserMode.Only;
        rig.Service.GetStatus().KernelAdvertisers.Should().Be(2, "a mode change does not move running advertisers");

        first!.Dispose();
        first.Dispose();
        rig.Service.GetStatus().KernelAdvertisers.Should().Be(1, "a second dispose counts nothing");

        rig.Service.Mode = LinuxUsbAdvertiserMode.Auto;
        var again = service.CreateBluetoothLEAdvertiserDevice();
        again.Should().BeOfType<LinuxStickAdvertiserDevice>("the freed set is used when the device connects again");
        rig.Service.GetStatus().KernelAdvertisers.Should().Be(1);

        second!.Dispose();
        rig.Service.GetStatus().KernelAdvertisers.Should().Be(0);
        again!.Dispose();
    }
}
