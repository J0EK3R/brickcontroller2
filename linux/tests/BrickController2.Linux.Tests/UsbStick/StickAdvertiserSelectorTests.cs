// The mode matrix: Off / Auto / Only against a stick that is present, absent or full, seen through LinuxBluetoothLEService.
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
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
        Service(null, LinuxUsbAdvertiserMode.Off).CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxAdvertiserDevice>();
    }

    [Fact]
    public void OffUsesTheKernelAndNeverOpensThePort()
    {
        using var rig = new StickRig();

        Service(rig, LinuxUsbAdvertiserMode.Off).CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxAdvertiserDevice>();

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

        Service(rig, LinuxUsbAdvertiserMode.Auto).CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxAdvertiserDevice>();
    }

    [Fact]
    public async Task AutoFallsBackToTheKernelWhenAllSetsAreInUse()
    {
        using var rig = new StickRig(maxSets: 1);
        var service = Service(rig, LinuxUsbAdvertiserMode.Auto);
        await StickRig.StartDeviceAsync(rig.Service);

        service.CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxAdvertiserDevice>();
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
        status.LastNoSlotUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task AutoWithAFullStickWarnsAndUsesTheKernel()
    {
        using var rig = new StickRig(maxSets: 1);
        var (service, selectorLog, _) = LoggedService(rig, LinuxUsbAdvertiserMode.Auto);
        await StickRig.StartDeviceAsync(rig.Service);

        service.CreateBluetoothLEAdvertiserDevice().Should().BeOfType<LinuxAdvertiserDevice>();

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
}
