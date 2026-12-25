// Autofac decorator of IBluetoothLEService that wraps every known device in the write gate.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control.Raw;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Control.Ble;

/// <summary>
/// A device behind a BLE address together with its raw profile.
/// </summary>
/// <param name="DeviceId">Device id (device type and address).</param>
/// <param name="Profile">Raw profile of the device type, or null.</param>
public sealed record AddressDevice(string DeviceId, IRawProfile? Profile);

/// <summary>
/// Finds the devices (and their raw profiles) behind a BLE address. Several devices can share one address (virtual
/// advertising devices), so the answer is a list.
/// </summary>
public interface IRawProfileLookup
{
    /// <summary>
    /// Returns the devices with this address (empty when there is none).
    /// </summary>
    /// <param name="address">Device address.</param>
    IReadOnlyList<AddressDevice> ForAddress(string address);
}

/// <summary>
/// Looks the devices up in the device manager and selects the profile by <c>DeviceType.ToString()</c>, so the code
/// compiles in channels where the device type does not exist.
/// </summary>
public sealed class DeviceManagerRawProfileLookup : IRawProfileLookup
{
    private readonly Lazy<IDeviceManager> _deviceManager;

    /// <summary>
    /// Creates the lookup (lazy: the BLE service is created before the device manager).
    /// </summary>
    /// <param name="deviceManager">Source of the devices.</param>
    public DeviceManagerRawProfileLookup(Lazy<IDeviceManager> deviceManager)
    {
        _deviceManager = deviceManager;
    }

    /// <inheritdoc />
    public IReadOnlyList<AddressDevice> ForAddress(string address)
    {
        try
        {
            return BrickController2.McpServer.Tools.ToolJson.Snapshot(_deviceManager.Value.Devices)
                .Where(d => string.Equals(d.Address, address, StringComparison.OrdinalIgnoreCase))
                .Select(d => new AddressDevice(d.Id, RawProfiles.Find(d.DeviceType.ToString())))
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}

/// <summary>
/// Wraps the devices returned by <see cref="GetKnownDeviceAsync"/> in <see cref="GatedBluetoothLEDevice"/> and registers
/// the connection (owner MCP when the connect was started inside a <see cref="ConnectionOrigin"/> scope, otherwise the
/// app). Everything else is forwarded unchanged. It is registered after the traffic capture, so it is the outermost
/// decorator and the capture still sees every write.
/// </summary>
public sealed class GatedBluetoothLEService : IBluetoothLEService
{
    private readonly IBluetoothLEService _inner;
    private readonly ConnectionRegistry _registry;
    private readonly IRawProfileLookup _profiles;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    /// <param name="inner">The decorated service.</param>
    /// <param name="registry">Connection registry.</param>
    /// <param name="profiles">Profile lookup.</param>
    /// <param name="time">Clock.</param>
    public GatedBluetoothLEService(IBluetoothLEService inner, ConnectionRegistry registry, IRawProfileLookup profiles, TimeProvider time)
    {
        _inner = inner;
        _registry = registry;
        _profiles = profiles;
        _time = time;
    }

    /// <inheritdoc />
    public Task<bool> IsBluetoothLESupportedAsync() => _inner.IsBluetoothLESupportedAsync();

    /// <inheritdoc />
    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => _inner.IsBluetoothLEAdvertisingSupportedAsync();

    /// <inheritdoc />
    public Task<bool> IsBluetoothOnAsync() => _inner.IsBluetoothOnAsync();

    /// <inheritdoc />
    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => _inner.ScanDevicesAsync(scanCallback, token);

    /// <inheritdoc />
    public async Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
    {
        // Read the marker before the first await (it flows anyway, this keeps the intent obvious).
        var mcpDeviceId = ConnectionOrigin.McpDeviceId(address);
        var device = await _inner.GetKnownDeviceAsync(address);
        if (device is null)
        {
            return null;
        }

        try
        {
            var candidates = _profiles.ForAddress(address);
            var owner = mcpDeviceId is null ? ConnectionOwner.App : ConnectionOwner.Mcp;
            var match = mcpDeviceId is null
                ? (candidates.Count == 1 ? candidates[0] : null) // app connect: only an unambiguous address is registered
                : new AddressDevice(mcpDeviceId, candidates.FirstOrDefault(c => string.Equals(c.DeviceId, mcpDeviceId, StringComparison.OrdinalIgnoreCase))?.Profile);

            var deviceId = match?.DeviceId;
            var wrapper = new GatedBluetoothLEDevice(device, address, owner, match?.Profile, _time, w => RemoveWrapper(deviceId, w));
            if (deviceId is not null)
            {
                _registry.Register(deviceId, address, owner, wrapper);
            }

            return wrapper;
        }
        catch
        {
            // Never break the connect: without the wrapper the device simply is not raw-capable.
            return device;
        }
    }

    // Called when the wrapped connection ended; an unregistered (ambiguous) connection has nothing to remove.
    private void RemoveWrapper(string? deviceId, GatedBluetoothLEDevice wrapper)
    {
        if (deviceId is not null)
        {
            _registry.RemoveWrapper(deviceId, wrapper);
        }
    }

    /// <inheritdoc />
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => _inner.CreateBluetoothLEAdvertiserDevice();
}
