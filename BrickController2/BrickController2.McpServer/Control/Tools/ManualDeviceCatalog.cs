// Read access to the manual devices (IManualDeviceManager) in the shape the two manual device tools need.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// The manual devices offered by <see cref="IManualDeviceManager"/>, filtered and ordered exactly like the page "Manually add
/// devices" (only available entries, by vendor and device type name), and matched against the stored devices by device type
/// and address like the page does. Nothing here knows a device type: the list is whatever the platform build registered.
/// </summary>
public sealed class ManualDeviceCatalog
{
    private readonly IManualDeviceManager _manual;
    private readonly IDeviceManager _devices;

    /// <summary>
    /// Creates the catalog.
    /// </summary>
    /// <param name="manual">Source of the factory data.</param>
    /// <param name="devices">Source of the stored devices.</param>
    public ManualDeviceCatalog(IManualDeviceManager manual, IDeviceManager devices)
    {
        _manual = manual;
        _devices = devices;
    }

    /// <summary>
    /// The id of a manual device, the same text as <c>Device.Id</c> of the stored device (<c>Type#Address</c>).
    /// </summary>
    /// <param name="data">The factory data.</param>
    public static string IdOf(IDeviceFactoryData data) => $"{data.DeviceType}#{data.Address}";

    /// <summary>
    /// All available manual devices in page order.
    /// </summary>
    public IReadOnlyList<IDeviceFactoryData> Available() => _manual.FactoryDataList
        .Where(d => d.IsAvailable)
        .OrderBy(d => d.VendorName)
        .ThenBy(d => d.DeviceTypeName)
        .ToArray();

    /// <summary>
    /// Whether a stored device with the same type and address exists (the rule of the page).
    /// </summary>
    /// <param name="data">The factory data.</param>
    public bool Exists(IDeviceFactoryData data)
        => ToolJson.Snapshot(_devices.Devices).Any(d => d.DeviceType == data.DeviceType && d.Address == data.Address);

    /// <summary>
    /// Describes one manual device for the answers.
    /// </summary>
    /// <param name="data">The factory data.</param>
    public JsonObject Describe(IDeviceFactoryData data) => new()
    {
        ["deviceId"] = IdOf(data),
        ["deviceType"] = data.DeviceType.ToString(),
        ["vendor"] = data.VendorName,
        ["typeName"] = data.DeviceTypeName,
        ["address"] = data.Address,
        ["name"] = data.Name,
        ["exists"] = Exists(data),
    };

    /// <summary>
    /// Finds an available manual device by its id (case-insensitive).
    /// </summary>
    /// <param name="available">The result of <see cref="Available"/>.</param>
    /// <param name="id">Id such as <c>MK6#Device1</c>.</param>
    public static IDeviceFactoryData? Find(IReadOnlyList<IDeviceFactoryData> available, string id)
        => available.FirstOrDefault(d => string.Equals(IdOf(d), id.Trim(), StringComparison.OrdinalIgnoreCase));
}
