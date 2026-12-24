// ManualDeviceService: the logic of the "manual devices" checklist (same semantics as the app's ManualDeviceListPage).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;

namespace BrickController2.Web.Services;

/// <summary>
/// One line of the checklist: a device the user can add by hand and the saved device that matches it (if any).
/// </summary>
/// <param name="Data">The factory data (type, name, address, defaults).</param>
/// <param name="Existing">The saved device with the same type and address, or null.</param>
public sealed record ManualEntry(IDeviceFactoryData Data, Device? Existing)
{
    /// <summary>
    /// Stable key of the entry (type + address), used for the check state.
    /// </summary>
    public string Key => KeyOf(Data.DeviceType, Data.Address);

    /// <summary>
    /// Builds the key for a type and an address.
    /// </summary>
    public static string KeyOf(DeviceType type, string address) => $"{type}|{address}";
}

/// <summary>
/// The entries of one vendor and device type ("Vendor - Type").
/// </summary>
/// <param name="Name">Group title.</param>
/// <param name="DeviceType">The device type of all entries.</param>
/// <param name="Entries">The entries in catalog order.</param>
public sealed record ManualGroup(string Name, DeviceType DeviceType, IReadOnlyList<ManualEntry> Entries);

/// <summary>
/// What an apply would change.
/// </summary>
/// <param name="ToCreate">Factory data of the devices to create.</param>
/// <param name="ToDelete">Saved devices to delete.</param>
public sealed record ManualPlan(IReadOnlyList<IDeviceFactoryData> ToCreate, IReadOnlyList<Device> ToDelete)
{
    /// <summary>
    /// True when nothing would change.
    /// </summary>
    public bool IsEmpty => ToCreate.Count == 0 && ToDelete.Count == 0;
}

/// <summary>
/// Builds the checklist and applies it. A device is "ticked" when it exists; ticking an unknown entry creates it,
/// unticking an existing one deletes it - exactly like the app.
/// </summary>
public sealed class ManualDeviceService
{
    private readonly IManualDeviceManager _catalog;
    private readonly IDeviceManager _devices;
    private readonly ICreationManager _creations;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public ManualDeviceService(IManualDeviceManager catalog, IDeviceManager devices, ICreationManager creations)
    {
        _catalog = catalog;
        _devices = devices;
        _creations = creations;
    }

    /// <summary>
    /// The available entries, grouped "Vendor - Type" and ordered by vendor and type name like in the app.
    /// </summary>
    public IReadOnlyList<ManualGroup> Groups()
    {
        var saved = Snapshots.Take(_devices.Devices);
        return _catalog.FactoryDataList
            .Where(d => d.IsAvailable)
            .OrderBy(d => d.VendorName)
            .ThenBy(d => d.DeviceTypeName)
            .GroupBy(d => (d.VendorName, d.DeviceType, d.DeviceTypeName))
            .Select(g => new ManualGroup(
                $"{g.Key.VendorName} - {g.Key.DeviceTypeName}",
                g.Key.DeviceType,
                g.Select(d => new ManualEntry(d, saved.FirstOrDefault(s => s.DeviceType == d.DeviceType && s.Address == d.Address))).ToList()))
            .ToList();
    }

    /// <summary>
    /// Compares the ticked keys with the saved devices.
    /// </summary>
    /// <param name="groups">The groups as shown.</param>
    /// <param name="ticked">Keys of the ticked entries.</param>
    public static ManualPlan Plan(IEnumerable<ManualGroup> groups, ISet<string> ticked)
    {
        var entries = groups.SelectMany(g => g.Entries).ToList();
        return new ManualPlan(
            entries.Where(e => e.Existing is null && ticked.Contains(e.Key)).Select(e => e.Data).ToList(),
            entries.Where(e => e.Existing is not null && !ticked.Contains(e.Key)).Select(e => e.Existing!).ToList());
    }

    /// <summary>
    /// Names of the creations that use one of the devices.
    /// </summary>
    public IReadOnlyList<string> CreationsUsing(IEnumerable<Device> devices)
    {
        var ids = devices.Select(d => d.Id).ToHashSet();
        return _creations.Creations.Where(c => c.GetDeviceIds().Any(ids.Contains)).Select(c => c.Name).ToList();
    }

    /// <summary>
    /// Creates and deletes the devices of the plan (connected devices to delete are disconnected first).
    /// </summary>
    public async Task ApplyAsync(ManualPlan plan)
    {
        foreach (var device in plan.ToDelete.Where(d => d.DeviceState != DeviceState.Disconnected))
        {
            await device.DisconnectAsync();
        }

        // the core's own helpers for this are internal; they simply loop over the single device calls
        foreach (var data in plan.ToCreate)
        {
            await _devices.CreateDeviceAsync(data.DeviceType, data.Name, data.Address, data.DeviceData);
        }

        foreach (var device in plan.ToDelete)
        {
            await _devices.DeleteDeviceAsync(device);
        }
    }
}
