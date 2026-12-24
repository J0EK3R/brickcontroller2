// GattModel: small immutable GATT model shared by the real BlueZ backend and the simulation.
using System;
using System.Collections.Generic;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// A GATT characteristic; <see cref="Path"/> identifies it in the backend (D-Bus object path or simulation key).
/// </summary>
/// <param name="Uuid">Characteristic UUID.</param>
/// <param name="Path">Backend specific identifier.</param>
public sealed record LinuxGattCharacteristic(Guid Uuid, string Path) : IGattCharacteristic;

/// <summary>
/// A GATT service with its characteristics.
/// </summary>
/// <param name="Uuid">Service UUID.</param>
/// <param name="Characteristics">The characteristics of the service.</param>
public sealed record LinuxGattService(Guid Uuid, IReadOnlyList<LinuxGattCharacteristic> Characteristics) : IGattService
{
    /// <summary>
    /// Characteristics exposed through the core interface.
    /// </summary>
    IEnumerable<IGattCharacteristic> IGattService.Characteristics => Characteristics;
}
