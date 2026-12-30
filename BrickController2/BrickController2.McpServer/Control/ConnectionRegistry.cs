// Who owns which connection: MCP (connected through a control tool) or the app (page, player, anything else).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control.Ble;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Owner of a connection.
/// </summary>
public enum ConnectionOwner
{
    /// <summary>
    /// Connected through <c>connect_device</c>.
    /// </summary>
    Mcp,

    /// <summary>
    /// Connected by the app itself.
    /// </summary>
    App,
}

/// <summary>
/// Marks the async flow of an MCP connect. <c>Device.ConnectAsync</c> asks the BLE service for the device exactly once;
/// the BLE decorator reads the marker there and so knows who started the connect, and for which device id (several
/// devices may share one address), without any core change.
/// <see cref="AsyncLocal{T}"/> flows through the awaits of the connect and does not leak into concurrent flows.
/// </summary>
public static class ConnectionOrigin
{
    private sealed record Marker(string DeviceId, string Address);

    private static readonly AsyncLocal<Marker?> Current = new();

    /// <summary>
    /// Marks the current flow as an MCP connect of the device until the scope is disposed.
    /// </summary>
    /// <param name="device">The device that is connected.</param>
    public static IDisposable BeginMcp(Device device) => BeginMcp(device.Id, device.Address);

    /// <summary>
    /// Marks the current flow as an MCP connect of a device id at an address until the scope is disposed.
    /// </summary>
    /// <param name="deviceId">Id of the device that is connected.</param>
    /// <param name="address">Address of the device that is connected.</param>
    public static IDisposable BeginMcp(string deviceId, string address)
    {
        var previous = Current.Value;
        Current.Value = new Marker(deviceId, address);
        return new Scope(previous);
    }

    /// <summary>
    /// The id of the device when the current flow is an MCP connect of this address, otherwise null.
    /// </summary>
    /// <param name="address">Device address.</param>
    public static string? McpDeviceId(string address)
        => Current.Value is { } marker && string.Equals(marker.Address, address, StringComparison.OrdinalIgnoreCase) ? marker.DeviceId : null;

    private sealed class Scope(Marker? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>
/// One known connection.
/// </summary>
public sealed class ConnectionEntry
{
    /// <summary>
    /// Creates the entry.
    /// </summary>
    /// <param name="deviceId">Device id (device type and address); the key of the entry.</param>
    /// <param name="address">Device address.</param>
    /// <param name="owner">Who connected.</param>
    /// <param name="wrapper">The BLE wrapper of this connection (null for devices without BLE).</param>
    public ConnectionEntry(string deviceId, string address, ConnectionOwner owner, GatedBluetoothLEDevice? wrapper)
    {
        DeviceId = deviceId;
        Address = address;
        Owner = owner;
        Wrapper = wrapper;
    }

    /// <summary>
    /// Device id (device type and address). Several devices can share an address, the id is unique.
    /// </summary>
    public string DeviceId { get; }

    /// <summary>
    /// Device address.
    /// </summary>
    public string Address { get; }

    /// <summary>
    /// Who connected.
    /// </summary>
    public ConnectionOwner Owner { get; }

    /// <summary>
    /// The BLE wrapper (carries the framer and the raw write path), or null.
    /// </summary>
    public GatedBluetoothLEDevice? Wrapper { get; internal set; }

    /// <summary>
    /// The device (set when an MCP connect succeeded).
    /// </summary>
    public Device? Device { get; internal set; }

    /// <summary>
    /// Channel types given at connect time.
    /// </summary>
    public ChannelPlan Plan { get; internal set; } = ChannelPlan.Empty;

    /// <summary>
    /// Set while MCP itself releases the connection.
    /// </summary>
    public bool Releasing { get; internal set; }
}

/// <summary>
/// Registry device id to connection (one entry per device, never shared between devices of one address). Entries are
/// created by the BLE decorator (one per connect), completed by the connect tool and removed when the connection ends. The device state is always checked on use, a stale entry is harmless.
/// </summary>
public sealed class ConnectionRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ConnectionEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Registers (replaces) the entry of a device; called for every connect.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <param name="address">Device address.</param>
    /// <param name="owner">Who connects.</param>
    /// <param name="wrapper">The BLE wrapper.</param>
    public ConnectionEntry Register(string deviceId, string address, ConnectionOwner owner, GatedBluetoothLEDevice? wrapper)
    {
        var entry = new ConnectionEntry(deviceId, address, owner, wrapper);
        lock (_lock)
        {
            _entries[deviceId] = entry;
        }

        return entry;
    }

    /// <summary>
    /// Finds the entry of a device id.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    public ConnectionEntry? Get(string deviceId)
    {
        lock (_lock)
        {
            return _entries.GetValueOrDefault(deviceId);
        }
    }

    /// <summary>
    /// Completes the entry of an MCP connect (creates it when the device has no BLE link).
    /// </summary>
    /// <param name="device">The connected device.</param>
    /// <param name="plan">Channel types of the connection.</param>
    public ConnectionEntry Adopt(Device device, ChannelPlan plan)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(device.Id, out var entry) || entry.Owner != ConnectionOwner.Mcp)
            {
                entry = new ConnectionEntry(device.Id, device.Address, ConnectionOwner.Mcp, null);
                _entries[device.Id] = entry;
            }

            entry.Device = device;
            entry.Plan = plan;
            entry.Releasing = false;
            return entry;
        }
    }

    /// <summary>
    /// The adopted MCP connections.
    /// </summary>
    public IReadOnlyList<ConnectionEntry> McpEntries()
    {
        lock (_lock)
        {
            return _entries.Values.Where(e => e.Owner == ConnectionOwner.Mcp && e.Device is not null).ToList();
        }
    }

    /// <summary>
    /// Returns the MCP entry of a device when MCP owns a live connection to it.
    /// </summary>
    /// <param name="device">The device.</param>
    public ConnectionEntry? GetOwned(Device device)
    {
        var entry = Get(device.Id);
        return entry is { Owner: ConnectionOwner.Mcp, Device: not null } && device.DeviceState != DeviceState.Disconnected ? entry : null;
    }

    /// <summary>
    /// Removes an entry (only when it is still the given one, so a newer connect is not dropped).
    /// </summary>
    /// <param name="entry">The entry to remove.</param>
    public void Remove(ConnectionEntry entry)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(entry.DeviceId, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(entry.DeviceId);
            }
        }
    }

    /// <summary>
    /// Removes the entry of a BLE wrapper whose connection ended.
    /// </summary>
    /// <param name="deviceId">Device id.</param>
    /// <param name="wrapper">The wrapper that ended.</param>
    public void RemoveWrapper(string deviceId, GatedBluetoothLEDevice wrapper)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(deviceId, out var current) && ReferenceEquals(current.Wrapper, wrapper) && current.Device is null)
            {
                // MCP-adopted entries are removed by the session (it needs them to clean up the leases).
                _entries.Remove(deviceId);
            }
        }
    }
}
