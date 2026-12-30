// One captured BLE telegram or connection event.
using System;

namespace BrickController2.McpServer.Ble;

/// <summary>
/// Direction of a captured BLE entry as seen from the app.
/// </summary>
public enum BleDirection
{
    /// <summary>
    /// App to device (writes, advertising, connect requests).
    /// </summary>
    Tx,

    /// <summary>
    /// Device to app (reads, notifications, scan results, remote disconnect).
    /// </summary>
    Rx,
}

/// <summary>
/// Kind of a captured BLE entry; the serialized names are listed in <see cref="BleKinds"/>.
/// </summary>
public enum BleKind
{
    /// <summary>
    /// GATT write with response.
    /// </summary>
    Write,
    /// <summary>
    /// GATT write without response.
    /// </summary>
    WriteNoResponse,
    /// <summary>
    /// GATT read.
    /// </summary>
    Read,
    /// <summary>
    /// GATT notification or indication.
    /// </summary>
    Notify,
    /// <summary>
    /// Notification subscription.
    /// </summary>
    Subscribe,
    /// <summary>
    /// Notification unsubscription.
    /// </summary>
    Unsubscribe,
    /// <summary>
    /// Advertising started.
    /// </summary>
    Advertise,
    /// <summary>
    /// Advertised data changed.
    /// </summary>
    AdvertiseUpdate,
    /// <summary>
    /// Advertising stopped.
    /// </summary>
    AdvertiseStop,
    /// <summary>
    /// Connection requested.
    /// </summary>
    Connect,
    /// <summary>
    /// Disconnect requested or reported by the device.
    /// </summary>
    Disconnect,
    /// <summary>
    /// Advertisement received while scanning (throttled per address).
    /// </summary>
    ScanResult,
}

/// <summary>
/// Conversion of <see cref="BleKind"/> and <see cref="BleDirection"/> to the snake_case names used by the tools.
/// </summary>
public static class BleKinds
{
    /// <summary>
    /// Snake case name of the kind (e.g. <c>write_no_response</c>).
    /// </summary>
    public static string Name(BleKind kind) => kind switch
    {
        BleKind.Write => "write",
        BleKind.WriteNoResponse => "write_no_response",
        BleKind.Read => "read",
        BleKind.Notify => "notify",
        BleKind.Subscribe => "subscribe",
        BleKind.Unsubscribe => "unsubscribe",
        BleKind.Advertise => "advertise",
        BleKind.AdvertiseUpdate => "advertise_update",
        BleKind.AdvertiseStop => "advertise_stop",
        BleKind.Connect => "connect",
        BleKind.Disconnect => "disconnect",
        _ => "scan_result",
    };

    /// <summary>
    /// Lower case name of the direction.
    /// </summary>
    public static string Name(BleDirection direction) => direction == BleDirection.Tx ? "tx" : "rx";
}

/// <summary>
/// One entry of the BLE traffic buffer. The data is a private copy (truncated to <see cref="BleTrafficBuffer.MaxDataBytes"/>).
/// </summary>
/// <param name="Timestamp">UTC time of the call.</param>
/// <param name="Address">Device address, or null for the shared advertiser.</param>
/// <param name="Direction">Direction as seen from the app.</param>
/// <param name="Kind">What happened.</param>
/// <param name="Characteristic">GATT characteristic, if any.</param>
/// <param name="ManufacturerId">Manufacturer id of advertised data, if any.</param>
/// <param name="Data">Copy of the first bytes of the payload.</param>
/// <param name="Length">Real payload length.</param>
/// <param name="Ok">Whether the operation succeeded.</param>
/// <param name="Error">Exception text if the operation failed.</param>
/// <param name="Detail">Optional extra text (e.g. the advertised device name of a scan result).</param>
public sealed record BleTrafficEntry(
    DateTimeOffset Timestamp,
    string? Address,
    BleDirection Direction,
    BleKind Kind,
    Guid? Characteristic,
    ushort? ManufacturerId,
    byte[] Data,
    int Length,
    bool Ok,
    string? Error,
    string? Detail);
