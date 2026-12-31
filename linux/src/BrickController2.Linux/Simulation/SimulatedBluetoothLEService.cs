// SimulatedBluetoothLEService: Bluetooth stack replacement for --simulate and tests.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Simulation;

/// <summary>
/// Pretends there is an adapter with two devices in range: an SBrick (GATT) and a MouldKing DIY module (advertising).
/// Connected GATT peripherals and created advertisers stay accessible for inspection.
/// </summary>
public sealed class SimulatedBluetoothLEService : IBluetoothLEService
{
    /// <summary>
    /// Address of the simulated SBrick.
    /// </summary>
    public const string SBrickAddress = "00:0B:57:00:00:01";

    /// <summary>
    /// Address of the simulated MouldKing DIY module.
    /// </summary>
    public const string MouldKingAddress = "11:22:33:44:55:66";

    /// <summary>
    /// Address of the simulated BuWizz 3 (advertisement only, it cannot be connected). It exists to have a device with
    /// device settings and servo / stepper channels in the simulation (device settings and channel setup pages).
    /// </summary>
    public const string BuWizz3Address = "98:7B:F3:00:00:03";

    private static readonly Guid RemoteControlService = new("4dc591b0-857c-41de-b5f1-15abda665b0c");
    private static readonly Guid RemoteControlCommand = new("02b8cbcc-0e25-4bda-8790-a15f53e6010f");
    private static readonly Guid QuickDrive = new("489a6ae0-c1ab-4c9c-bdb2-11d373c1b7fb");
    private static readonly Guid DeviceInformationService = new("0000180a-0000-1000-8000-00805f9b34fb");
    private static readonly Guid FirmwareRevision = new("00002a26-0000-1000-8000-00805f9b34fb");
    private static readonly Guid HardwareRevision = new("00002a27-0000-1000-8000-00805f9b34fb");

    private readonly ConcurrentDictionary<string, SimulatedGattDevice> _devices = new();
    private readonly ConcurrentBag<SimulatedAdvertiserDevice> _advertisers = new();
    private readonly IStickAdvertiserSelector? _stick;

    /// <summary>
    /// Creates the simulation.
    /// </summary>
    /// <param name="stick">The USB stick selector. When the stick mode is not Off the simulation asks it first, like the real
    /// service does, so a full or missing stick (a fake stick in the UI smoke test) shows in the simulated host as well.</param>
    public SimulatedBluetoothLEService(IStickAdvertiserSelector? stick = null) => _stick = stick;

    /// <summary>
    /// All simulated GATT peripherals that were requested so far, by address.
    /// </summary>
    public IReadOnlyDictionary<string, SimulatedGattDevice> Devices => _devices;

    /// <summary>
    /// All advertisers created so far.
    /// </summary>
    public IReadOnlyCollection<SimulatedAdvertiserDevice> Advertisers => _advertisers;

    /// <inheritdoc />
    public Task<bool> IsBluetoothLESupportedAsync() => Task.FromResult(true);

    /// <inheritdoc />
    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Task.FromResult(true);

    /// <inheritdoc />
    public Task<bool> IsBluetoothOnAsync() => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                scanCallback(CreateSBrickScanResult());
                scanCallback(CreateMouldKingScanResult());
                scanCallback(CreateBuWizz3ScanResult());
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        return true;
    }

    /// <inheritdoc />
    public Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
    {
        IBluetoothLEDevice device = _devices.GetOrAdd(address, CreateSBrick);
        return Task.FromResult<IBluetoothLEDevice?>(device);
    }

    /// <inheritdoc />
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice()
    {
        // the stick first, like LinuxBluetoothLEService: with Only there is no fallback to a (here simulated) kernel advertiser
        if (_stick is { Mode: not LinuxUsbAdvertiserMode.Off })
        {
            var onStick = _stick.TryCreateAdvertiserDevice();
            if (onStick is not null || _stick.Mode == LinuxUsbAdvertiserMode.Only)
            {
                if (onStick is null)
                {
                    StickConnectAttempt.NoteNoAdvertiser();
                }

                return onStick;
            }
        }

        var advertiser = new SimulatedAdvertiserDevice();
        _advertisers.Add(advertiser);
        return advertiser;
    }

    /// <summary>
    /// Creates a simulated SBrick with plausible firmware, hardware and battery readings.
    /// </summary>
    private static SimulatedGattDevice CreateSBrick(string address)
    {
        var device = new SimulatedGattDevice(address, CreateSBrickServices());
        device.SetReadValue(FirmwareRevision, "4.17"u8.ToArray());
        device.SetReadValue(HardwareRevision, "6.1"u8.ToArray());
        device.SetReadValue(RemoteControlCommand, [0xDC, 0x05]); // raw ADC value -> about 7.4 V
        return device;
    }

    /// <summary>
    /// Scan result of an SBrick: Vengit manufacturer data 0x0198 with a product-type record.
    /// </summary>
    private static ScanResult CreateSBrickScanResult()
    {
        byte[] manufacturerData = [0x98, 0x01, 0x02, 0x00, 0x00];
        return new ScanResult("SBrick", SBrickAddress, new Dictionary<byte, byte[]>
        {
            [0xFF] = manufacturerData,
            [0x09] = "SBrick"u8.ToArray(),
        });
    }

    /// <summary>
    /// Scan result of a MouldKing DIY module (manufacturer id 0xAC33).
    /// </summary>
    private static ScanResult CreateMouldKingScanResult()
    {
        byte[] manufacturerData = [0x33, 0xAC, 0x00, 0x01];
        return new ScanResult("MK DIY", MouldKingAddress, new Dictionary<byte, byte[]>
        {
            [0xFF] = manufacturerData,
        });
    }

    /// <summary>
    /// The service tree the SBrick driver validates against.
    /// </summary>
    private static ScanResult CreateBuWizz3ScanResult()
    {
        // company id 0x054E, "BW", hardware generation 3 - the pattern the core uses to recognise a BuWizz 3
        byte[] manufacturerData = [0x4E, 0x05, 0x42, 0x57, 0x03, 0x01];
        return new ScanResult("BuWizz 3", BuWizz3Address, new Dictionary<byte, byte[]>
        {
            [0xFF] = manufacturerData,
            [0x09] = "BuWizz 3"u8.ToArray(),
        });
    }

    private static IReadOnlyList<LinuxGattService> CreateSBrickServices() =>
    [
        new LinuxGattService(DeviceInformationService,
        [
            new LinuxGattCharacteristic(FirmwareRevision, "sim/fw"),
            new LinuxGattCharacteristic(HardwareRevision, "sim/hw"),
        ]),
        new LinuxGattService(RemoteControlService,
        [
            new LinuxGattCharacteristic(RemoteControlCommand, "sim/rc"),
            new LinuxGattCharacteristic(QuickDrive, "sim/qd"),
        ]),
    ];
}
