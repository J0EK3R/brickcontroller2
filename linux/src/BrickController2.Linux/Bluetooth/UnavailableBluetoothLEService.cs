// UnavailableBluetoothLEService: stand-in when no Bluetooth stack can be used (no adapter, no BlueZ).
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// Reports Bluetooth as unavailable so that the UI shows a clear message instead of failing.
/// </summary>
public sealed class UnavailableBluetoothLEService : IBluetoothLEService
{
    /// <inheritdoc />
    public Task<bool> IsBluetoothLESupportedAsync() => Task.FromResult(false);

    /// <inheritdoc />
    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Task.FromResult(false);

    /// <inheritdoc />
    public Task<bool> IsBluetoothOnAsync() => Task.FromResult(false);

    /// <inheritdoc />
    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => Task.FromResult(false);

    /// <inheritdoc />
    public Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address) => Task.FromResult<IBluetoothLEDevice?>(null);

    /// <inheritdoc />
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => null;
}
