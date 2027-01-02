using System;
using System.Linq;
using System.Text;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.UI.Services.AppIdentifier;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// Manager for MouldKing devices
/// </summary>
public class MouldKingDeviceManager : BluetoothDeviceManagerBase,
    IMouldKingDeviceManager
{
    private const int AppIdentifierLength = 2; // MouldKing protocol defines 2 bytes for the app identifier

    /// <summary>
    /// Local name prefixes (case-insensitive) of modules that use the Control Plus protocol with four channels (MKH4.0).
    /// </summary>
    private static readonly string[] MKH4NamePrefixes = ["YX-01", "YX-05"];

    /// <summary>
    /// Local name prefixes (case-insensitive) of modules that use the Control Plus protocol with six channels (MKH6.0).
    /// The real hub seen on the test bench is called "YX-0227X6".
    /// </summary>
    private static readonly string[] MKH6NamePrefixes = ["YX-02", "YX-06"];

    private readonly ReadOnlyMemory<byte> _appIdentifier;

    public MouldKingDeviceManager(IAppIdentifierService appIdentifierService)
    {
        _appIdentifier = appIdentifierService.GetAppId(AppIdentifierLength);
    }

    public ReadOnlyMemory<byte> GetAppId() => _appIdentifier;

    /// <summary>
    /// Detects an MKH4.0 / MKH6.0 module by the advertised service UUID. Both hubs may advertise the same UUID, so the
    /// advertised name decides: an MKH6.0 name yields MKH6, every other name MKH4 (unchanged behaviour).
    /// A non-empty name is required on purpose: the UUID alone cannot tell the two hubs apart (both advertise 0xAF30,
    /// only the name prefix differs), and on Windows the UUID-only advertisement arrives before the scan response that
    /// carries the name. A nameless match would create a wrong (MKH4) or nameless device for an MKH6.0; the hub is
    /// found as soon as the advertisement with the name arrives.
    /// </summary>
    /// <param name="template">Device template filled from the scan result; it must carry a device name.</param>
    /// <param name="serviceGuid">One 128-bit service UUID found in the advertisement.</param>
    /// <param name="device">The recognized device, or default if the UUID is unknown.</param>
    /// <returns>True if the UUID identifies an MKH4.0 or MKH6.0 module.</returns>
    protected override bool TryGetDeviceByServiceUiid(FoundDevice template, Guid serviceGuid, out FoundDevice device)
    {
        // this is prefered way however UUID might not be available on some platforms
        device = serviceGuid switch
        {
            // MouldKing MKH4.0 / MKH6.0
            // (the name is required: see the doc comment, the UUID alone does not identify the hub type)
            { } when serviceGuid == MKControlPlusBase.MOULD_KING_HUB_SCAN_SERVICE_UUID && !string.IsNullOrEmpty(template.DeviceName)
                => CreateHubDevice(template, IsMKH6Name(Encoding.UTF8.GetBytes(template.DeviceName)) ? DeviceType.MKH6 : DeviceType.MKH4),

            _ => default
        };

        return device.DeviceType != DeviceType.Unknown;
    }

    /// <summary>
    /// Detects the module by its advertised complete local name, which also works if the advertisement
    /// contains no service UUID (see <see cref="TryGetDeviceByServiceUiid"/>).
    /// </summary>
    /// <param name="template">Device template filled from the scan result; it must carry a device name.</param>
    /// <param name="localName">Raw advertised local name bytes.</param>
    /// <param name="device">The recognized device, or default if the name is unknown.</param>
    /// <returns>True if the name identifies an MKH4.0 or MKH6.0 module.</returns>
    protected override bool TryGetDeviceByCompleteLocalName(FoundDevice template, ReadOnlySpan<byte> localName, out FoundDevice device)
    {
        // same requirement as the UUID based detection: the device needs a name
        if (!string.IsNullOrEmpty(template.DeviceName))
        {
            if (IsMKH4Name(localName))
            {
                device = CreateHubDevice(template, DeviceType.MKH4);
                return true;
            }

            if (IsMKH6Name(localName))
            {
                device = CreateHubDevice(template, DeviceType.MKH6);
                return true;
            }
        }

        device = default;
        return false;
    }

    /// <summary>
    /// Builds the found device of an MKH4.0 / MKH6.0 module: the device type is set and the name shown in the app gets
    /// the type in front of the advertised name (for example "MKH6.0 - YX-0227X6"). Only the stored name changes, the
    /// detection and the connection use the address, never the stored name. Devices that were stored earlier keep their
    /// name, because a rescan does not touch an already known device (same type and address).
    /// </summary>
    /// <param name="template">Device template filled from the scan result; it must carry the advertised name.</param>
    /// <param name="deviceType">Detected type, <see cref="DeviceType.MKH4"/> or <see cref="DeviceType.MKH6"/>.</param>
    /// <returns>The found device with type and display name.</returns>
    private static FoundDevice CreateHubDevice(FoundDevice template, DeviceType deviceType)
    {
        var typeLabel = deviceType == DeviceType.MKH6 ? "MKH6.0" : "MKH4.0";
        return template with { DeviceType = deviceType, DeviceName = $"{typeLabel} - {template.DeviceName}" };
    }

    /// <summary>
    /// True if the local name (ASCII/UTF-8 bytes) starts with one of the known MKH4.0 prefixes.
    /// </summary>
    /// <param name="localName">Raw advertised local name bytes.</param>
    /// <returns>True for a name that belongs to an MKH4.0 module.</returns>
    internal static bool IsMKH4Name(ReadOnlySpan<byte> localName) => HasAnyPrefix(localName, MKH4NamePrefixes);

    /// <summary>
    /// True if the local name (ASCII/UTF-8 bytes) starts with one of the known MKH6.0 prefixes.
    /// </summary>
    /// <param name="localName">Raw advertised local name bytes.</param>
    /// <returns>True for a name that belongs to an MKH6.0 module.</returns>
    internal static bool IsMKH6Name(ReadOnlySpan<byte> localName) => HasAnyPrefix(localName, MKH6NamePrefixes);

    /// <summary>
    /// True if the (non-empty) local name starts with one of the prefixes, ignoring case.
    /// </summary>
    /// <param name="localName">Raw advertised local name bytes.</param>
    /// <param name="prefixes">Prefixes to compare with.</param>
    private static bool HasAnyPrefix(ReadOnlySpan<byte> localName, string[] prefixes)
    {
        if (localName.IsEmpty)
        {
            return false;
        }

        var name = Encoding.UTF8.GetString(localName);
        return prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    protected override bool TryGetDeviceByManufacturerData(ScanResult scanResult,
        FoundDevice template,
        ushort manufacturerId,
        ReadOnlySpan<byte> manufacturerData,
        out FoundDevice device)
    {
        switch (manufacturerId)
        {
            case 0xac33:
                device = template with { DeviceType = DeviceType.MK_DIY };
                return true;
        }

        // no match
        device = default;
        return false;
    }
}
