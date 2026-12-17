// Autofac decorator of IBluetoothLEService that captures all BLE traffic of the app.
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Ble;

/// <summary>
/// Decorates the platform <see cref="IBluetoothLEService"/>: the returned devices and advertisers are wrapped so
/// every telegram is recorded. All calls are forwarded unchanged. Register it with
/// <c>RegisterDecorator&lt;TrafficCapturingBluetoothLEService, IBluetoothLEService&gt;()</c> after the other decorators
/// so it sees the traffic of all of them.
/// </summary>
public sealed class TrafficCapturingBluetoothLEService : IBluetoothLEService
{
    // At most one scan result entry per device and interval; otherwise the scan floods the buffer.
    private static readonly TimeSpan ScanResultInterval = TimeSpan.FromSeconds(1);

    private readonly IBluetoothLEService _inner;
    private readonly BleTrafficBuffer _traffic;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, long> _lastScanResult = new();

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    /// <param name="inner">The decorated service.</param>
    /// <param name="traffic">Target buffer.</param>
    /// <param name="time">Clock for the scan result throttle.</param>
    public TrafficCapturingBluetoothLEService(IBluetoothLEService inner, BleTrafficBuffer traffic, TimeProvider time)
    {
        _inner = inner;
        _traffic = traffic;
        _time = time;
    }

    /// <inheritdoc />
    public Task<bool> IsBluetoothLESupportedAsync() => _inner.IsBluetoothLESupportedAsync();

    /// <inheritdoc />
    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => _inner.IsBluetoothLEAdvertisingSupportedAsync();

    /// <inheritdoc />
    public Task<bool> IsBluetoothOnAsync() => _inner.IsBluetoothOnAsync();

    /// <inheritdoc />
    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token)
        => _inner.ScanDevicesAsync(result =>
        {
            RecordScanResult(result);
            scanCallback(result);
        }, token);

    /// <inheritdoc />
    public async Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
    {
        var device = await _inner.GetKnownDeviceAsync(address);
        return device is null ? null : new TrafficCapturingBluetoothLEDevice(device, address, _traffic);
    }

    /// <inheritdoc />
    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice()
    {
        var advertiser = _inner.CreateBluetoothLEAdvertiserDevice();
        return advertiser is null ? null : new TrafficCapturingAdvertiserDevice(advertiser, _traffic);
    }

    /// <summary>
    /// Records a scan result unless one was recorded for the same address within the throttle interval.
    /// </summary>
    private void RecordScanResult(ScanResult result)
    {
        if (!_traffic.IsCapturing)
        {
            return;
        }

        try
        {
            var now = _time.GetTimestamp();
            _lastScanResult.TryGetValue(result.DeviceAddress, out var last);
            if (last != 0 && _time.GetElapsedTime(last, now) < ScanResultInterval)
            {
                return;
            }

            _lastScanResult[result.DeviceAddress] = now;
            ushort? manufacturerId = null;
            ReadOnlySpan<byte> data = default;
            if (result.TryGetManufacturerData(out var manufacturerData) && manufacturerData.Length >= 2)
            {
                // The first two bytes of the manufacturer specific data are the company id (little endian).
                manufacturerId = (ushort)(manufacturerData[0] | (manufacturerData[1] << 8));
                data = manufacturerData[2..];
            }

            _traffic.Record(result.DeviceAddress, BleDirection.Rx, BleKind.ScanResult, data, manufacturerId: manufacturerId, detail: result.DeviceName);
        }
        catch
        {
            // Capturing must never throw into the scan path.
        }
    }
}
