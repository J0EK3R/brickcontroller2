using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.FxBricks;
using BrickController2.DeviceManagement.Vengit;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using FluentAssertions;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement;

/// <summary>
/// Checks that devices keep sending their output values while the writes fail, so a stop is not lost
/// when many writes in a row fail on a link that stays up.
/// </summary>
public class ResendUnsentOutputTests
{
    private const string DeviceInformation = "0000180a-0000-1000-8000-00805f9b34fb";
    private const string FirmwareRevision = "00002a26-0000-1000-8000-00805f9b34fb";
    private const string HardwareRevision = "00002a27-0000-1000-8000-00805f9b34fb";
    private const string ModelNumber = "00002a24-0000-1000-8000-00805f9b34fb";

    // clearly more failures than any device has send attempts
    private const int FailuresBeforeRecovery = 40;

    /// <summary>
    /// How to build one kind of device and how to recognize the frames of its output channel 0.
    /// </summary>
    private sealed record DeviceCase(
        Func<IBluetoothLEService, Device> Create,
        IReadOnlyList<IGattService> Services,
        Func<byte[], bool> IsChannelFrame,
        Func<byte[], bool> IsStopFrame,
        int StopFramesAfterSuccess,
        IReadOnlyList<byte[]>? NotificationsOnEnable = null);

    // a Technic Move hub announces a drive motor on its first port, the device waits for such a message before it starts
    private static readonly byte[] DriveMotorAttached =
        [9, 0, LegoWirelessProtocol.MESSAGE_TYPE_HUB_ATTACHED_IO, LegoWirelessProtocol.PORT_DRIVE_MOTOR_1, LegoWirelessProtocol.HUB_EVENT_ATTACHED, 0x2e, 0x00, 0, 0];

    private static readonly Dictionary<string, DeviceCase> Cases = new()
    {
        ["SBrick"] = new(
            ble => new SBrickDevice("SBrick", "00:00:00:00:00:01", Mock.Of<IDeviceRepository>(), ble),
            [
                new FlakyGattService(DeviceInformation, FirmwareRevision, HardwareRevision),
                new FlakyGattService("4dc591b0-857c-41de-b5f1-15abda665b0c", "02b8cbcc-0e25-4bda-8790-a15f53e6010f", "489a6ae0-c1ab-4c9c-bdb2-11d373c1b7fb"),
            ],
            // quick drive frame: 4 channels, bit 0 is the direction, bit 1 is always set
            data => data.Length == 4,
            data => data.All(b => (b & 0xfc) == 0),
            // the SBrick repeats every change 10 times
            StopFramesAfterSuccess: 10),

        ["SBrickLight"] = new(
            ble => new SBrickLightDevice("SBrickLight", "00:00:00:00:00:02", [], [], Mock.Of<IDeviceRepository>(), ble),
            [
                new FlakyGattService(DeviceInformation, FirmwareRevision, HardwareRevision),
                new FlakyGattService("4dc591b0-857c-41de-b5f1-15abda665b0c", "02b8cbcc-0e25-4bda-8790-a15f53e6010f"),
            ],
            // set all lights command for bank 0, which holds channel 0
            data => data.Length > 2 && data[0] == 0x36 && (data[1] & 0x01) == 0,
            data => data.Skip(2).All(b => b == 0),
            StopFramesAfterSuccess: 1),

        ["BuWizz2"] = new(
            ble => new BuWizz2Device("BuWizz2", "00:00:00:00:00:03", [], [], Mock.Of<IDeviceRepository>(), ble),
            [
                new FlakyGattService("4e050000-74fb-4481-88b3-9919b1676e93", "000092d1-0000-1000-8000-00805f9b34fb"),
                new FlakyGattService(DeviceInformation, FirmwareRevision, ModelNumber),
            ],
            // 0x10 = output values, 0x11 = output level
            data => data.Length == 6 && data[0] == 0x10,
            data => data.Skip(1).Take(4).All(b => b == 0),
            StopFramesAfterSuccess: 1),

        ["PfxBrick"] = new(
            ble => new PfxBrickDevice("PfxBrick", "00:00:00:00:00:04", [], Mock.Of<IDeviceRepository>(), ble),
            [new FlakyGattService("49535343-fe7d-4ae5-8fa9-9fafd205e455", "49535343-8841-43f4-a8d4-ecbe34729bb3")],
            // motor speed command for channel 0 with any of the speeds used by the tests, or the initial command for all channels
            data => new short[] { 0, 100, 50 }.Any(speed => data.SequenceEqual(PfxProtocol.SetMotorSpeed(0, speed)))
                || data.SequenceEqual(PfxProtocol.SetMotorSpeed(int.MaxValue, 0)),
            data => data.SequenceEqual(PfxProtocol.SetMotorSpeed(0, 0)) || data.SequenceEqual(PfxProtocol.SetMotorSpeed(int.MaxValue, 0)),
            StopFramesAfterSuccess: 1),

        ["TechnicMove"] = new(
            ble => new TechnicMoveDevice("TechnicMove", "00:00:00:00:00:05", [], Mock.Of<IDeviceRepository>(), ble),
            [new FlakyGattService(LegoWirelessProtocol.ServiceUuid, [new FlakyGattCharacteristic(LegoWirelessProtocol.CharacteristicUuid)])],
            // write direct command for the first drive motor port, the last byte is the power
            data => data.Length == 8 && data[2] == LegoWirelessProtocol.PORT_OUTPUT_COMMAND && data[3] == LegoWirelessProtocol.PORT_DRIVE_MOTOR_1,
            data => data[^1] == 0,
            StopFramesAfterSuccess: 1,
            NotificationsOnEnable: [DriveMotorAttached]),
    };

    public static TheoryData<string> DeviceNames => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task StopAfterManyFailedWrites_IsSentWhenWritesWorkAgain(string name)
    {
        // Arrange: a running device, writes then fail more often than there are send attempts
        var (device, ble, deviceCase) = await ConnectAndDriveAsync(name);
        ble.Device.FailWrites = true;

        // Act: stop while the writes fail, let all attempts fail, then let the link recover
        device.SetOutput(0, 0f);
        await ble.Device.WaitForFailedAttemptsAsync(FailuresBeforeRecovery);
        var writesBefore = ble.Device.Writes.Count;
        ble.Device.FailWrites = false;

        // Assert: the stop still arrives
        await ble.Device.Invoking(d => d.WaitForWriteAsync(deviceCase.IsStopFrame, writesBefore, TimeSpan.FromSeconds(5))).Should().NotThrowAsync();
    }

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task ChangedValueAfterManyFailedWrites_IsSentWhenWritesWorkAgain(string name)
    {
        // Arrange
        var (device, ble, deviceCase) = await ConnectAndDriveAsync(name);
        ble.Device.FailWrites = true;

        // Act: change to another non-zero value while the writes fail
        device.SetOutput(0, 0.5f);
        await ble.Device.WaitForFailedAttemptsAsync(FailuresBeforeRecovery);
        var writesBefore = ble.Device.Writes.Count;
        var driveFrame = ble.Device.Writes.Last(deviceCase.IsChannelFrame);
        ble.Device.FailWrites = false;

        // Assert: a frame of the channel that differs from the previous drive frame and is no stop arrives
        await ble.Device.Invoking(d => d.WaitForWriteAsync(
                data => deviceCase.IsChannelFrame(data) && !deviceCase.IsStopFrame(data) && !data.SequenceEqual(driveFrame),
                writesBefore,
                TimeSpan.FromSeconds(5)))
            .Should().NotThrowAsync();
    }

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task StopWithWorkingWrites_IsSentAsOftenAsBefore(string name)
    {
        // Arrange
        var (device, ble, deviceCase) = await ConnectAndDriveAsync(name);
        var writesBefore = ble.Device.Writes.Count;

        // Act
        device.SetOutput(0, 0f);
        await WaitForStopFramesAsync(ble.Device, deviceCase, writesBefore, deviceCase.StopFramesAfterSuccess);

        // Assert: no further stop frame follows (a negative check, it can only wait for a short time)
        await Task.Delay(300);
        ble.Device.Writes.Skip(writesBefore).Count(d => deviceCase.IsChannelFrame(d) && deviceCase.IsStopFrame(d))
            .Should().Be(deviceCase.StopFramesAfterSuccess);
    }

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task FailingWrites_AreRetriedWithADelay(string name)
    {
        // Arrange
        var (device, ble, _) = await ConnectAndDriveAsync(name);
        ble.Device.FailWrites = true;

        // Act: collect 30 failed attempts
        device.SetOutput(0, 0f);
        await ble.Device.WaitForFailedAttemptsAsync(30);

        // Assert: the 20 attempts after the first 10 took at least 100 ms, so there is a pause of about 10 ms between them
        // (an endless loop without a pause would need microseconds; only a lower bound is checked, so a slow machine cannot fail it)
        ble.Device.TimeBetweenFailedAttempts(10, 30).Should().BeGreaterThan(TimeSpan.FromMilliseconds(100));
    }

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task Disconnect_DuringPermanentFailure_EndsTheLoop(string name)
    {
        // Arrange
        var (device, ble, _) = await ConnectAndDriveAsync(name);
        ble.Device.FailWrites = true;
        device.SetOutput(0, 0f);
        await ble.Device.WaitForFailedAttemptsAsync(FailuresBeforeRecovery);

        // Act
        await device.Invoking(d => d.DisconnectAsync()).Should().CompleteWithinAsync(TimeSpan.FromSeconds(5));

        // Assert: nothing is attempted any more (a negative check, it can only wait for a short time)
        var attempts = ble.Device.FailedAttempts;
        await Task.Delay(200);
        ble.Device.FailedAttempts.Should().Be(attempts);
    }

    /// <summary>
    /// Connects a device, waits for its initial zeros, waits until it is driving channel 0 at full speed and returns it.
    /// </summary>
    private static async Task<(Device Device, FlakyBleService Ble, DeviceCase Case)> ConnectAndDriveAsync(string name)
    {
        var deviceCase = Cases[name];
        var ble = new FlakyBleService(deviceCase.Services);
        foreach (var notification in deviceCase.NotificationsOnEnable ?? [])
        {
            ble.Device.NotificationsOnEnable.Add(notification);
        }

        var device = deviceCase.Create(ble);

        await device.ConnectAsync(false, _ => { }, [], startOutputProcessing: true, requestDeviceInformation: false, CancellationToken.None);

        // let the output loop send its initial zeros first, only then the value is not overwritten by the loop start
        await ble.Device.WaitForWriteAsync(deviceCase.IsChannelFrame);
        device.SetOutput(0, 1f);
        await ble.Device.WaitForWriteAsync(data => deviceCase.IsChannelFrame(data) && !deviceCase.IsStopFrame(data));

        return (device, ble, deviceCase);
    }

    /// <summary>
    /// Waits until the given number of stop frames arrived from the given index on.
    /// </summary>
    private static async Task WaitForStopFramesAsync(FlakyBleDevice device, DeviceCase deviceCase, int fromIndex, int count)
    {
        bool IsStop(byte[] data) => deviceCase.IsChannelFrame(data) && deviceCase.IsStopFrame(data);

        while (true)
        {
            // count and wait position come from the same snapshot, so no frame can slip in between
            var writes = device.Writes;
            if (writes.Skip(fromIndex).Count(IsStop) >= count)
            {
                return;
            }

            await device.WaitForWriteAsync(IsStop, writes.Count);
        }
    }
}
