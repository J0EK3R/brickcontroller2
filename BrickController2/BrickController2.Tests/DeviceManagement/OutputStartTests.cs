using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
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
/// Checks that the outputs of Bluetooth LE devices are reset when the output processing is started, not later inside the output loop:
/// a value set right after the connection must reach the device, a value left from before the connection must not.
/// The tests keep the thread pool busy for a moment, so they must not run in parallel with other tests.
/// </summary>
[CollectionDefinition(nameof(OutputStartTests), DisableParallelization = true)]
[Collection(nameof(OutputStartTests))]
public class OutputStartTests
{
    private const string DeviceInformation = "0000180a-0000-1000-8000-00805f9b34fb";
    private const string FirmwareRevision = "00002a26-0000-1000-8000-00805f9b34fb";
    private const string HardwareRevision = "00002a27-0000-1000-8000-00805f9b34fb";
    private const string ModelNumber = "00002a24-0000-1000-8000-00805f9b34fb";

    /// <summary>
    /// How to build one kind of device and how to recognize its writes. Frames that do not carry output values
    /// (like the BuWizz 2 output level) are not output frames.
    /// </summary>
    private sealed record DeviceCase(
        Func<IBluetoothLEService, Device> Create,
        IReadOnlyList<IGattService> Services,
        Func<byte[], bool> IsOutputFrame,
        Func<byte[], bool> IsZeroFrame);

    private static readonly Dictionary<string, DeviceCase> Cases = new()
    {
        ["SBrick"] = new(
            ble => new SBrickDevice("SBrick", "00:00:00:00:00:01", Mock.Of<IDeviceRepository>(), ble),
            [
                new FakeGattService(DeviceInformation, FirmwareRevision, HardwareRevision),
                new FakeGattService("4dc591b0-857c-41de-b5f1-15abda665b0c", "02b8cbcc-0e25-4bda-8790-a15f53e6010f", "489a6ae0-c1ab-4c9c-bdb2-11d373c1b7fb"),
            ],
            // quick drive frame: 4 channels, bit 0 is the direction, bit 1 is always set
            data => data.Length == 4,
            data => data.All(b => (b & 0xfc) == 0)),

        ["BuWizz"] = new(
            ble => new BuWizzDevice("BuWizz", "00:00:00:00:00:02", [], Mock.Of<IDeviceRepository>(), ble),
            [new FakeGattService("0000ffe0-0000-1000-8000-00805f9b34fb", "0000ffe1-0000-1000-8000-00805f9b34fb")],
            // 4 channel bytes + output level
            data => data.Length == 5,
            data => data.Take(4).All(b => (b & 0x3f) == 0)),

        ["BuWizz2"] = new(
            ble => new BuWizz2Device("BuWizz2", "00:00:00:00:00:03", [], [], Mock.Of<IDeviceRepository>(), ble),
            [
                new FakeGattService("4e050000-74fb-4481-88b3-9919b1676e93", "000092d1-0000-1000-8000-00805f9b34fb"),
                new FakeGattService(DeviceInformation, FirmwareRevision, ModelNumber),
            ],
            // 0x10 = output values, 0x11 = output level
            data => data.Length == 6 && data[0] == 0x10,
            data => data.Skip(1).All(b => b == 0)),

        ["CircuitCube"] = new(
            ble => new CircuitCubeDevice("Cube", "00:00:00:00:00:04", Mock.Of<IDeviceRepository>(), ble),
            [
                new FakeGattService("6e400001-b5a3-f393-e0a9-e50e24dcca9e", "6e400002-b5a3-f393-e0a9-e50e24dcca9e", "6e400003-b5a3-f393-e0a9-e50e24dcca9e"),
                new FakeGattService(DeviceInformation, FirmwareRevision, HardwareRevision),
            ],
            // stop command is the single character '0', everything else is a drive command
            data => true,
            data => data.SequenceEqual(new[] { (byte)'0' })),

        ["WeDo2"] = new(
            ble => new Wedo2Device("WeDo", "00:00:00:00:00:05", Mock.Of<IDeviceRepository>(), ble),
            [
                new FakeGattService("00004f0e-1212-efde-1523-785feabcd123",
                    "00001565-1212-efde-1523-785feabcd123", "00001560-1212-efde-1523-785feabcd123", "00001563-1212-efde-1523-785feabcd123"),
                new FakeGattService(DeviceInformation, FirmwareRevision),
            ],
            // motor frame: port, 1, 1, power
            data => data.Length == 4,
            data => data[3] == 0),

        ["MK_DIY"] = new(
            ble => new MK_DIY("MK", "00:00:00:00:00:06", Mock.Of<IDeviceRepository>(), ble),
            [new FakeGattService("0000ae3a-0000-1000-8000-00805f9b34fb", "0000ae3b-0000-1000-8000-00805f9b34fb")],
            // the 4 channel values sit at offset 4, 0x80 means stopped
            data => data.Length == 18,
            data => data.Skip(4).Take(4).All(b => b == 0x80)),
    };

    public static TheoryData<string> DeviceNames => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task ValueSetRightAfterConnect_ReachesTheDevice(string name)
    {
        // Arrange
        var (device, ble, deviceCase) = Create(name);

        // Act: the output loop must not get a chance to run before the value is set
        using (new ThreadPoolStarvation())
        {
            await ConnectAsync(device);
            device.SetOutput(0, 1f);
        }

        // Assert: some write after the connection carries a non-zero value
        var write = await ble.Device.WaitForWriteAsync(w => deviceCase.IsOutputFrame(w.Data) && !deviceCase.IsZeroFrame(w.Data));
        write.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task ValueSetBeforeConnect_IsNotSent(string name)
    {
        // Arrange
        var (device, ble, deviceCase) = Create(name);
        device.SetOutput(0, 1f);

        // Act
        await ConnectAsync(device);
        var first = await ble.Device.WaitForWriteAsync(w => deviceCase.IsOutputFrame(w.Data));

        // Assert: the device starts with zeros
        deviceCase.IsZeroFrame(first.Data).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task ConnectWithoutValues_SendsInitialZeros(string name)
    {
        // Arrange
        var (device, ble, deviceCase) = Create(name);

        // Act
        await ConnectAsync(device);
        var first = await ble.Device.WaitForWriteAsync(w => deviceCase.IsOutputFrame(w.Data));

        // Assert
        deviceCase.IsZeroFrame(first.Data).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(DeviceNames))]
    public async Task Reconnect_StartsWithZerosAgain(string name)
    {
        // Arrange: connect, drive, disconnect, leave a value behind
        var (device, ble, deviceCase) = Create(name);
        await ConnectAsync(device);
        device.SetOutput(0, 1f);
        await ble.Device.WaitForWriteAsync(w => deviceCase.IsOutputFrame(w.Data) && !deviceCase.IsZeroFrame(w.Data));
        await device.DisconnectAsync();
        device.SetOutput(0, 0.5f);
        var writesBefore = ble.Device.Writes.Count;

        // Act
        await ConnectAsync(device, reconnect: true);
        var first = await ble.Device.WaitForWriteAsync(w => deviceCase.IsOutputFrame(w.Data), fromIndex: writesBefore);

        // Assert: the first output frame after the reconnect is a zero frame
        deviceCase.IsZeroFrame(first.Data).Should().BeTrue();
    }

    [Fact]
    public async Task BuWizz2_OutputLevelSetRightAfterConnect_ReachesTheDevice()
    {
        // Arrange
        var (device, ble, _) = Create("BuWizz2");

        // Act: select a level that differs from the default one without letting the output loop run
        using (new ThreadPoolStarvation())
        {
            await ConnectAsync(device);
            device.SetOutputLevel(3);
        }

        // Assert: the level frame is 0x11 followed by level + 1
        var write = await ble.Device.WaitForWriteAsync(w => w.Data.SequenceEqual(new byte[] { 0x11, 4 }));
        write.Should().NotBeNull();
    }

    private static (Device Device, RecordingBleService Ble, DeviceCase Case) Create(string name)
    {
        var deviceCase = Cases[name];
        var ble = new RecordingBleService(deviceCase.Services);
        return (deviceCase.Create(ble), ble, deviceCase);
    }

    private static Task<DeviceConnectionResult> ConnectAsync(Device device, bool reconnect = false)
        => device.ConnectAsync(reconnect, _ => { }, [], startOutputProcessing: true, requestDeviceInformation: false, CancellationToken.None);

    /// <summary>
    /// Occupies all thread pool threads, so tasks queued meanwhile (like the output loop) do not start until it is disposed.
    /// </summary>
    private sealed class ThreadPoolStarvation : IDisposable
    {
        private readonly ManualResetEventSlim _release = new(false);

        public ThreadPoolStarvation()
        {
            ThreadPool.GetMinThreads(out var minWorkers, out _);
            var blockers = Math.Max(ThreadPool.ThreadCount, minWorkers);
            using var allRunning = new CountdownEvent(blockers);

            for (var i = 0; i < blockers; i++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    allRunning.Signal();
                    _release.Wait();
                }, null);
            }

            // do not return before all threads are taken; up to the minimum the pool creates them at once,
            // further tasks have to wait for the (slow) thread injection
            allRunning.Wait(TimeSpan.FromSeconds(30));
        }

        public void Dispose()
        {
            _release.Set();
        }
    }
}
