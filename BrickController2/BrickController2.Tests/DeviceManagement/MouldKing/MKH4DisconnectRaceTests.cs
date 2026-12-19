// Tests that the MKH4.0 module never writes with a missing characteristic when a notification
// acknowledgement or a message write runs after (or during) a disconnect.

using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Reproduces the race between the fire-and-forget acknowledgement of a notification and the disconnect cleanup.
/// </summary>
public class MKH4DisconnectRaceTests
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>
    /// Characteristic UUID of the notify characteristic (0xAE3C) in the Bluetooth base UUID.
    /// </summary>
    private static readonly Guid NotifyUuid = BluetoothLowEnergy.GetGuid(0xae3c);

    /// <summary>
    /// Creates a device that looks connected (BLE device and write characteristic set).
    /// </summary>
    private static (MKH4 Device, Mock<IBluetoothLEDevice> Ble) CreateConnectedDevice()
    {
        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), Mock.Of<IBluetoothLEService>());
        var ble = new Mock<IBluetoothLEDevice>();
        ble.Setup(b => b.WriteNoResponseAsync(It.IsAny<IGattCharacteristic>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        SetField(device, typeof(BluetoothDevice), "_bleDevice", ble.Object);
        SetField(device, typeof(MKControlPlusBase), "_characteristic_AE3B_Write_No_Response", Mock.Of<IGattCharacteristic>());
        return (device, ble);
    }

    private static void SetField(object target, Type owner, string name, object? value)
        => owner.GetField(name, AnyInstance)!.SetValue(target, value);

    private static SemaphoreSlim GetWriteLock(MKH4 device)
        => (SemaphoreSlim)typeof(MKControlPlusBase).GetField("_writeLock", AnyInstance)!.GetValue(device)!;

    /// <summary>
    /// Simulates the disconnect: cleanup clears the characteristics, DisconnectInternalAsync clears the BLE device
    /// afterwards. With <paramref name="clearBleDevice"/> = false only the first step is done, which is the window
    /// where the BLE device is still set but the characteristic is already null.
    /// </summary>
    private static void SimulateDisconnect(MKH4 device, bool clearBleDevice)
    {
        typeof(MKControlPlusBase).GetMethod("BeforeDisconnectCleanup", AnyInstance)!.Invoke(device, null);
        if (clearBleDevice)
        {
            SetField(device, typeof(BluetoothDevice), "_bleDevice", null);
        }
    }

    /// <summary>
    /// Delivers a complete "ready" message (T01711W) as AE3C notification.
    /// </summary>
    private static void Notify(MKH4 device)
        => typeof(MKControlPlusBase).GetMethod("OnCharacteristicChanged", AnyInstance)!.Invoke(device, [NotifyUuid, "T01711W"u8.ToArray()]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acknowledge_AfterDisconnect_DoesNotWrite(bool clearBleDevice)
    {
        var (device, ble) = CreateConnectedDevice();
        var writeLock = GetWriteLock(device);

        // another writer holds the lock, so the acknowledgement task is parked in WaitAsync
        await writeLock.WaitAsync(TestContext.Current.CancellationToken);
        Notify(device);

        // the disconnect happens while the acknowledgement is still waiting
        SimulateDisconnect(device, clearBleDevice);
        writeLock.Release();

        // the parked acknowledgement takes the lock again as soon as it was released
        await writeLock.WaitAsync(TestContext.Current.CancellationToken);
        writeLock.Release();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        ble.Verify(b => b.WriteNoResponseAsync(It.IsAny<IGattCharacteristic>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Acknowledge_WhileConnected_WritesTheAckByte()
    {
        var (device, ble) = CreateConnectedDevice();

        Notify(device);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        ble.Verify(b => b.WriteNoResponseAsync(It.IsNotNull<IGattCharacteristic>(), new byte[] { 0x01 }, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteMessage_AfterDisconnect_ReturnsFalseWithoutWriting(bool clearBleDevice)
    {
        var (device, ble) = CreateConnectedDevice();
        SimulateDisconnect(device, clearBleDevice);

        var method = typeof(MKControlPlusBase).GetMethod("WriteMessageAsync", AnyInstance)!;
        var result = await (Task<bool>)method.Invoke(device, ["T002W", TestContext.Current.CancellationToken])!;

        result.Should().BeFalse();
        ble.Verify(b => b.WriteNoResponseAsync(It.IsAny<IGattCharacteristic>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Connects a device whose BLE device reports the given services and returns the result plus the BLE mock.
    /// </summary>
    private static async Task<(DeviceConnectionResult Result, Mock<IBluetoothLEDevice> Ble)> ConnectAsync(IEnumerable<IGattService>? services)
    {
        var ble = new Mock<IBluetoothLEDevice>();
        ble.Setup(b => b.ConnectAndDiscoverServicesAsync(It.IsAny<bool>(), It.IsAny<Action<Guid, byte[]?>>(), It.IsAny<Action<IBluetoothLEDevice>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(services);
        ble.Setup(b => b.EnableNotificationAsync(It.IsAny<IGattCharacteristic>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        ble.Setup(b => b.DisconnectAsync()).Returns(Task.CompletedTask);
        ble.Setup(b => b.WriteNoResponseAsync(It.IsAny<IGattCharacteristic>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var service = new Mock<IBluetoothLEService>();
        service.Setup(s => s.GetKnownDeviceAsync(It.IsAny<string>())).ReturnsAsync(ble.Object);

        var device = new MKH4("Module", "address", Array.Empty<NamedSetting>(), Mock.Of<IDeviceRepository>(), service.Object);
        var result = await device.ConnectAsync(false, _ => { }, Array.Empty<ChannelConfiguration>(), false, false, TestContext.Current.CancellationToken);
        return (result, ble);
    }

    /// <summary>
    /// Builds the AE3A service with a notify characteristic (AE3C) and optionally the write characteristic (AE3B).
    /// </summary>
    private static IGattService[] BuildServices(bool withWriteCharacteristic)
    {
        var characteristics = new List<IGattCharacteristic>();
        var notify = new Mock<IGattCharacteristic>();
        notify.SetupGet(c => c.Uuid).Returns(BluetoothLowEnergy.GetGuid(0xae3c));
        characteristics.Add(notify.Object);
        if (withWriteCharacteristic)
        {
            var write = new Mock<IGattCharacteristic>();
            write.SetupGet(c => c.Uuid).Returns(BluetoothLowEnergy.GetGuid(0xae3b));
            characteristics.Add(write.Object);
        }

        var service = new Mock<IGattService>();
        service.SetupGet(s => s.Uuid).Returns(BluetoothLowEnergy.GetGuid(0xae3a));
        service.SetupGet(s => s.Characteristics).Returns(characteristics);
        return [service.Object];
    }

    [Fact]
    public async Task Connect_WithoutServices_FailsWithoutAnyWrite()
    {
        var (result, ble) = await ConnectAsync(null);

        result.Should().Be(DeviceConnectionResult.Error);
        ble.Verify(b => b.WriteNoResponseAsync(It.IsAny<IGattCharacteristic>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
        ble.Verify(b => b.DisconnectAsync(), Times.Once);
    }

    [Fact]
    public async Task Connect_WithoutWriteCharacteristic_FailsWithoutAnyWrite()
    {
        var (result, ble) = await ConnectAsync(BuildServices(withWriteCharacteristic: false));

        result.Should().Be(DeviceConnectionResult.Error);
        ble.Verify(b => b.WriteNoResponseAsync(It.IsAny<IGattCharacteristic>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
