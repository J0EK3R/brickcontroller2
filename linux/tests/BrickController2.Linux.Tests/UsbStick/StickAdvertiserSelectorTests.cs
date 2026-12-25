// The mode matrix: Off / Auto / Only against a stick that is present, absent or full, seen through LinuxBluetoothLEService.
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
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
}
