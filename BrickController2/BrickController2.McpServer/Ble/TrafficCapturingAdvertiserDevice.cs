// Pass-through wrapper of IBluetoothLEAdvertiserDevice that records the advertised telegrams.
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using System;

namespace BrickController2.McpServer.Ble;

/// <summary>
/// Forwards every call to the wrapped advertiser unchanged and records start/update/stop in the <see cref="BleTrafficBuffer"/>.
/// </summary>
public sealed class TrafficCapturingAdvertiserDevice : IBluetoothLEAdvertiserDevice
{
    private readonly IBluetoothLEAdvertiserDevice _inner;
    private readonly BleTrafficBuffer _traffic;

    /// <summary>
    /// Creates the wrapper.
    /// </summary>
    /// <param name="inner">The real advertiser.</param>
    /// <param name="traffic">Target buffer.</param>
    public TrafficCapturingAdvertiserDevice(IBluetoothLEAdvertiserDevice inner, BleTrafficBuffer traffic)
    {
        _inner = inner;
        _traffic = traffic;
    }

    /// <summary>
    /// Update spacing of the wrapped advertiser. It must be forwarded explicitly: the interface has a default
    /// implementation, which would silently replace the value of the platform.
    /// </summary>
    public TimeSpan MinUpdateInterval => _inner.MinUpdateInterval;

    /// <summary>
    /// Waits for the wrapped advertiser to keep the last data on air. It must be forwarded explicitly: the interface
    /// has a default implementation that only waits, which would silently replace the hold of a shaper that shares
    /// advertising sets between devices. Nothing is recorded, the call does not change what is advertised.
    /// </summary>
    /// <param name="duration">Time the data has to stay on air.</param>
    public Task KeepOnAirAsync(TimeSpan duration) => _inner.KeepOnAirAsync(duration);

    /// <summary>
    /// Tells whether the wrapped advertiser knows the real time on air. It must be forwarded like
    /// <see cref="KeepOnAirAsync"/>, otherwise the handler would shorten the hold of a shaper by the time since the handover.
    /// </summary>
    public bool TracksTimeOnAir => _inner.TracksTimeOnAir;

    /// <inheritdoc />
    public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
        => CaptureAsync(() => _inner.StartAdvertiseAsync(advertisingIterval, txPowerLevel, manufacturerId, rawData), BleKind.Advertise, manufacturerId, rawData);

    /// <inheritdoc />
    public Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
        => CaptureAsync(() => _inner.UpdateAdvertisedDataAsync(manufacturerId, rawData), BleKind.AdvertiseUpdate, manufacturerId, rawData);

    /// <inheritdoc />
    public Task StopAdvertiseAsync()
        => CaptureAsync(_inner.StopAdvertiseAsync, BleKind.AdvertiseStop, null, null);

    /// <inheritdoc />
    public void Dispose() => _inner.Dispose();

    /// <summary>
    /// Runs the operation and records it, including failures (which are rethrown unchanged).
    /// </summary>
    private async Task CaptureAsync(Func<Task> operation, BleKind kind, ushort? manufacturerId, byte[]? data)
    {
        // Snapshot the payload before the call: the advertiser callers reuse their telegram buffers.
        var snapshot = data is null || !_traffic.IsCapturing ? null : (byte[])data.Clone();
        try
        {
            await operation();
            _traffic.Record(null, BleDirection.Tx, kind, snapshot, manufacturerId: manufacturerId);
        }
        catch (Exception ex)
        {
            _traffic.Record(null, BleDirection.Tx, kind, snapshot, manufacturerId: manufacturerId, ok: false, error: ex.Message);
            throw;
        }
    }
}
