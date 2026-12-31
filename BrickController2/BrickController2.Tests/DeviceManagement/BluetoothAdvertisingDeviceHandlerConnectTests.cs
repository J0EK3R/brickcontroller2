// Connect tests of BluetoothAdvertisingDeviceHandler.
// A device must never look connected when the Bluetooth service gave no advertiser (e.g. no free advertising set),
// and devices of one type share one advertiser (design, not a bug).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.DeviceManagement;

/// <summary>
/// Handler tests with a fake <see cref="IBluetoothLEService"/> whose advertiser creation can be switched on and off.
/// Only a private test device type is used, never a real (frozen) device class.
/// </summary>
public class BluetoothAdvertisingDeviceHandlerConnectTests
{
    /// <summary>
    /// Bluetooth service double: hands out advertiser devices while <see cref="HasFreeSet"/> is true, otherwise null.
    /// </summary>
    private sealed class FakeBleService
    {
        public Mock<IBluetoothLEService> Mock { get; } = new();

        public bool HasFreeSet { get; set; }

        public int CreateCalls { get; private set; }

        public FakeBleService(bool hasFreeSet)
        {
            HasFreeSet = hasFreeSet;
            Mock.Setup(s => s.CreateBluetoothLEAdvertiserDevice()).Returns(() =>
            {
                CreateCalls++;
                return HasFreeSet ? new Mock<IBluetoothLEAdvertiserDevice>().Object : null;
            });
        }
    }

    /// <summary>
    /// Minimal advertising device. The handler is created per Bluetooth service (so two devices built on the same
    /// service share it, exactly like real devices of one DeviceType share the static handler of their class).
    /// </summary>
    private sealed class TestAdvertisingDevice : BluetoothAdvertisingDevice
    {
        private static readonly ConditionalWeakTable<IBluetoothLEService, BluetoothAdvertisingDeviceHandler> Handlers = new();

        public TestAdvertisingDevice(string address, IBluetoothLEService ble)
            : base("test", address, Mock.Of<IDeviceRepository>(), ble)
        {
        }

        public override DeviceType DeviceType => DeviceType.Unknown;

        public override int NumberOfChannels => 1;

        protected override ushort ManufacturerId => 0xFFF0;

        public override void SetOutput(int channel, float value)
        {
        }

        protected override void InitDevice()
        {
        }

        protected override void DisconnectDevice()
        {
        }

        protected override BluetoothAdvertisingDeviceHandler GetBluetoothAdvertisingDeviceHandler()
            => Handlers.GetValue(_bleService, ble => new BluetoothAdvertisingDeviceHandler(
                ble, 0xFFF0, (bool connect, out byte[] data) => { data = [1, 2, 3]; return true; }, TimeSpan.FromSeconds(3)));

        /// <summary>
        /// Connect with the arguments the tests do not care about.
        /// </summary>
        public Task<DeviceConnectionResult> ConnectAsync(bool startOutputProcessing = false)
            => ConnectAsync(false, _ => { }, [], startOutputProcessing, false, CancellationToken.None);
    }

    [Fact]
    public async Task Connect_WithoutAdvertiser_FailsAndLeavesDeviceDisconnected()
    {
        var ble = new FakeBleService(hasFreeSet: false);
        var device = new TestAdvertisingDevice("A", ble.Mock.Object);

        (await device.ConnectAsync()).Should().Be(DeviceConnectionResult.Error);

        device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task Connect_SecondAttemptWithoutAdvertiser_StillFails()
    {
        // Before the fix the first failure left the device in the handler list and the 2nd attempt returned "Connected".
        var ble = new FakeBleService(hasFreeSet: false);
        var device = new TestAdvertisingDevice("A", ble.Mock.Object);

        await device.ConnectAsync();
        (await device.ConnectAsync()).Should().Be(DeviceConnectionResult.Error);
        (await device.ConnectAsync(startOutputProcessing: true)).Should().Be(DeviceConnectionResult.Error);

        device.DeviceState.Should().Be(DeviceState.Disconnected);
        ble.CreateCalls.Should().Be(3, "every attempt asks the service again");
    }

    [Fact]
    public async Task Connect_AfterAFailure_SucceedsOnceAnAdvertiserIsAvailable()
    {
        var ble = new FakeBleService(hasFreeSet: false);
        var device = new TestAdvertisingDevice("A", ble.Mock.Object);
        await device.ConnectAsync();

        ble.HasFreeSet = true;

        (await device.ConnectAsync()).Should().Be(DeviceConnectionResult.Ok);
        device.DeviceState.Should().Be(DeviceState.Connected);
    }

    [Fact]
    public async Task Connect_SecondDeviceOfAFailedType_AsksTheServiceAgain()
    {
        // The retry is per handler, not only for "the first connected device".
        var ble = new FakeBleService(hasFreeSet: false);
        var first = new TestAdvertisingDevice("A", ble.Mock.Object);
        var second = new TestAdvertisingDevice("B", ble.Mock.Object);
        await first.ConnectAsync();

        ble.HasFreeSet = true;

        (await second.ConnectAsync()).Should().Be(DeviceConnectionResult.Ok);
    }

    [Fact]
    public async Task Connect_TwoDevicesOfOneType_ShareOneAdvertiser()
    {
        // MK4 #2 / #3 design: one handler per DeviceType, ONE advertiser for all of its devices.
        var ble = new FakeBleService(hasFreeSet: true);
        var first = new TestAdvertisingDevice("A", ble.Mock.Object);
        var second = new TestAdvertisingDevice("B", ble.Mock.Object);

        (await first.ConnectAsync()).Should().Be(DeviceConnectionResult.Ok);
        (await second.ConnectAsync()).Should().Be(DeviceConnectionResult.Ok);

        ble.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task Disconnect_OfTheLastDevice_ReleasesTheAdvertiser_AndAnewConnectAsksAgain()
    {
        var ble = new FakeBleService(hasFreeSet: true);
        var device = new TestAdvertisingDevice("A", ble.Mock.Object);
        await device.ConnectAsync();
        await device.DisconnectAsync();

        ble.HasFreeSet = false;

        (await device.ConnectAsync()).Should().Be(DeviceConnectionResult.Error);
        ble.CreateCalls.Should().Be(2);
    }
}
