// IBlueZClient: thin facade over the BlueZ D-Bus API; everything above it is unit-tested with a fake.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Linux.BlueZ;

/// <summary>
/// The operations the Bluetooth backend needs from BlueZ. Implemented by <see cref="BlueZClient"/>.
/// </summary>
public interface IBlueZClient : IAsyncDisposable
{
    /// <summary>
    /// True when the configured adapter exists.
    /// </summary>
    Task<bool> AdapterExistsAsync();

    /// <summary>
    /// True when the adapter is powered on.
    /// </summary>
    Task<bool> IsPoweredAsync();

    /// <summary>
    /// True when the adapter offers LEAdvertisingManager1.
    /// </summary>
    Task<bool> HasAdvertisingManagerAsync();

    /// <summary>
    /// Number of advertisements bluetoothd itself holds (<c>ActiveInstances</c> of LEAdvertisingManager1); null when it
    /// cannot be read. Used to tell the instances of bluetoothd from orphans of an earlier run of this host.
    /// </summary>
    Task<int?> GetActiveAdvertisingInstancesAsync();

    /// <summary>
    /// Starts LE discovery with duplicate data reporting.
    /// </summary>
    Task StartDiscoveryAsync();

    /// <summary>
    /// Stops discovery (no error when it is not running).
    /// </summary>
    Task StopDiscoveryAsync();

    /// <summary>
    /// Subscribes to device appearances and property changes; every call delivers the complete current state of the device.
    /// </summary>
    /// <param name="callback">Called for each update.</param>
    /// <returns>Dispose to unsubscribe.</returns>
    IDisposable SubscribeDeviceUpdates(Action<BlueZDeviceInfo> callback);

    /// <summary>
    /// The device with the given address if BlueZ knows it (cache), else null.
    /// </summary>
    Task<BlueZDeviceInfo?> FindDeviceAsync(string address);

    /// <summary>
    /// Connects the device.
    /// </summary>
    Task ConnectAsync(string devicePath, CancellationToken token);

    /// <summary>
    /// Disconnects the device.
    /// </summary>
    Task DisconnectAsync(string devicePath);

    /// <summary>
    /// Waits until BlueZ resolved the GATT database of the connected device.
    /// </summary>
    /// <returns>False on timeout or when the device disconnected meanwhile.</returns>
    Task<bool> WaitServicesResolvedAsync(string devicePath, TimeSpan timeout, CancellationToken token);

    /// <summary>
    /// The GATT services of a connected device.
    /// </summary>
    Task<IReadOnlyList<BlueZServiceInfo>> GetServicesAsync(string devicePath);

    /// <summary>
    /// Reports connection state changes of a device.
    /// </summary>
    IDisposable SubscribeConnection(string devicePath, Action<bool> connectedChanged);

    /// <summary>
    /// Reports value changes (notifications) of a characteristic.
    /// </summary>
    IDisposable SubscribeCharacteristic(string characteristicPath, Action<byte[]> valueChanged);

    /// <summary>
    /// Reads a characteristic.
    /// </summary>
    Task<byte[]> ReadValueAsync(string characteristicPath, CancellationToken token);

    /// <summary>
    /// Writes a characteristic, with or without response.
    /// </summary>
    Task WriteValueAsync(string characteristicPath, byte[] data, bool withResponse, CancellationToken token);

    /// <summary>
    /// Enables notifications of a characteristic.
    /// </summary>
    Task StartNotifyAsync(string characteristicPath);

    /// <summary>
    /// Disables notifications of a characteristic.
    /// </summary>
    Task StopNotifyAsync(string characteristicPath);

    /// <summary>
    /// Registers (or replaces) a BlueZ advertisement carrying manufacturer data.
    /// </summary>
    /// <param name="advertisementId">Unique small number that names the exported advertisement object.</param>
    /// <param name="manufacturerId">Company id.</param>
    /// <param name="data">Payload after the company id.</param>
    /// <param name="intervalMs">Requested advertising interval in milliseconds.</param>
    /// <param name="connectable">True: a <c>peripheral</c> advertisement (connectable; BlueZ may add a Flags field in front of the data).
    /// False: a <c>broadcast</c> advertisement (non-connectable, BlueZ adds no Flags field, so the manufacturer data starts at PDU byte 12).</param>
    Task RegisterAdvertisementAsync(int advertisementId, ushort manufacturerId, byte[] data, int intervalMs, bool connectable);

    /// <summary>
    /// Unregisters and removes an advertisement.
    /// </summary>
    Task UnregisterAdvertisementAsync(int advertisementId);
}
