// ScanAdRebuilder: BlueZ gives parsed advertisement properties; the core wants the raw "AD type -> bytes" map back.
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BrickController2.Linux.BlueZ;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// Rebuilds the advertisement data map the managers read: 0xFF manufacturer data (company id first, little endian),
/// 0x09 complete local name, 0x07 128-bit service UUIDs and 0x16 service data.
/// </summary>
public static class ScanAdRebuilder
{
    private const byte AdTypeServiceData128 = 0x21; // service data with a 128-bit UUID

    /// <summary>
    /// Converts the BlueZ view of a device into a scan result.
    /// </summary>
    /// <param name="device">Device properties.</param>
    public static ScanResult Rebuild(BlueZDeviceInfo device)
    {
        var data = new Dictionary<byte, byte[]>();

        if (device.ManufacturerData.Count > 0)
        {
            // only the first company id is passed on (the managers look at exactly one)
            var (companyId, payload) = device.ManufacturerData.First();
            var bytes = new byte[2 + payload.Length];
            bytes[0] = (byte)(companyId & 0xFF);
            bytes[1] = (byte)(companyId >> 8);
            payload.CopyTo(bytes, 2);
            data[BluetoothLowEnergy.ADTYPE_MANUFACTURER_SPECIFIC] = bytes;
        }

        if (!string.IsNullOrEmpty(device.Name))
        {
            data[BluetoothLowEnergy.ADTYPE_LOCAL_NAME_COMPLETE] = Encoding.UTF8.GetBytes(device.Name);
        }

        if (device.Uuids.Count > 0)
        {
            data[BluetoothLowEnergy.ADTYPE_COMPLETE_SERVICE_128BIT] = device.Uuids.SelectMany(u => u.To128BitByteArray()).ToArray();
        }

        if (device.ServiceData.Count > 0)
        {
            var (uuid, payload) = device.ServiceData.First();
            data[AdTypeServiceData128] = uuid.To128BitByteArray().Concat(payload).ToArray();
        }

        return new ScanResult(device.Name, device.Address, data);
    }

    /// <summary>
    /// Maps "AA:BB:CC:DD:EE:FF" to the BlueZ object path below an adapter.
    /// </summary>
    /// <param name="adapter">Adapter name like hci0.</param>
    /// <param name="address">Device address.</param>
    public static string DevicePath(string adapter, string address) => $"/org/bluez/{adapter}/dev_{address.ToUpperInvariant().Replace(':', '_')}";
}
