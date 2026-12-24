// BlueZModels: plain data the BlueZ facade hands to the logic layer (no D-Bus types leak out of BlueZClient).
using System;
using System.Collections.Generic;

namespace BrickController2.Linux.BlueZ;

/// <summary>
/// The properties of a BlueZ <c>org.bluez.Device1</c> object that the host cares about.
/// </summary>
/// <param name="Path">D-Bus object path, for example /org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF.</param>
/// <param name="Address">Device address "AA:BB:CC:DD:EE:FF".</param>
/// <param name="Name">Remote name from the advertisement, null when not known.</param>
/// <param name="Alias">BlueZ alias (falls back to the address when there is no name).</param>
/// <param name="Rssi">Last RSSI, null when unknown.</param>
/// <param name="Connected">True while connected.</param>
/// <param name="ServicesResolved">True when the GATT database was read.</param>
/// <param name="ManufacturerData">Manufacturer data by company id (payload without the id).</param>
/// <param name="ServiceData">Service data by service UUID.</param>
/// <param name="Uuids">Advertised service UUIDs.</param>
public sealed record BlueZDeviceInfo(
    string Path,
    string Address,
    string? Name,
    string? Alias,
    short? Rssi,
    bool Connected,
    bool ServicesResolved,
    IReadOnlyDictionary<ushort, byte[]> ManufacturerData,
    IReadOnlyDictionary<Guid, byte[]> ServiceData,
    IReadOnlyList<Guid> Uuids);

/// <summary>
/// A GATT characteristic of a connected device.
/// </summary>
/// <param name="Path">D-Bus object path.</param>
/// <param name="Uuid">Characteristic UUID.</param>
public sealed record BlueZCharacteristicInfo(string Path, Guid Uuid);

/// <summary>
/// A GATT service with its characteristics.
/// </summary>
/// <param name="Path">D-Bus object path.</param>
/// <param name="Uuid">Service UUID.</param>
/// <param name="Characteristics">Characteristics of the service.</param>
public sealed record BlueZServiceInfo(string Path, Guid Uuid, IReadOnlyList<BlueZCharacteristicInfo> Characteristics);

/// <summary>
/// A BlueZ method call failed; <see cref="ErrorName"/> is the D-Bus error name (for example org.bluez.Error.InProgress).
/// </summary>
public sealed class BlueZException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="errorName">D-Bus error name.</param>
    /// <param name="message">Error text.</param>
    public BlueZException(string errorName, string message)
        : base($"{errorName}: {message}") => ErrorName = errorName;

    /// <summary>
    /// D-Bus error name.
    /// </summary>
    public string ErrorName { get; }

    /// <summary>
    /// True for "operation already in progress" errors that are worth a retry.
    /// </summary>
    public bool IsInProgress => ErrorName.EndsWith("InProgress", StringComparison.Ordinal);
}
