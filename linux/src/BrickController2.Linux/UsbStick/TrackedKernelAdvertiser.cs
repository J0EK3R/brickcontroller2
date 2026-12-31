// TrackedKernelAdvertiser: an advertiser of the kernel that is counted in the status of the USB stick while it lives.
using System;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Hands every call to the real kernel advertiser and releases the count lease of
/// <see cref="LinuxStickService.TrackKernelAdvertiser"/> when it is disposed. Because the count ends with the advertiser, it is
/// right after a disconnect, a reconnect onto the stick, a mode change or the loss of the stick without any bookkeeping there.
/// All members of the interface are forwarded, including the ones that have a default implementation (the core reads them).
/// </summary>
public sealed class TrackedKernelAdvertiser : IBluetoothLEAdvertiserDevice
{
    private readonly IBluetoothLEAdvertiserDevice _inner;
    private readonly IDisposable _lease;

    /// <summary>
    /// Wraps an advertiser of the kernel.
    /// </summary>
    /// <param name="inner">The real advertiser.</param>
    /// <param name="lease">The count lease; released when the advertiser is disposed.</param>
    public TrackedKernelAdvertiser(IBluetoothLEAdvertiserDevice inner, IDisposable lease)
    {
        _inner = inner;
        _lease = lease;
    }

    /// <summary>
    /// The advertiser that does the work.
    /// </summary>
    public IBluetoothLEAdvertiserDevice Inner => _inner;

    /// <inheritdoc />
    public TimeSpan MinUpdateInterval => _inner.MinUpdateInterval;

    /// <inheritdoc />
    public bool TracksTimeOnAir => _inner.TracksTimeOnAir;

    /// <inheritdoc />
    public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
        => _inner.StartAdvertiseAsync(advertisingIterval, txPowerLevel, manufacturerId, rawData);

    /// <inheritdoc />
    public Task StopAdvertiseAsync() => _inner.StopAdvertiseAsync();

    /// <inheritdoc />
    public Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData) => _inner.UpdateAdvertisedDataAsync(manufacturerId, rawData);

    /// <inheritdoc />
    public Task KeepOnAirAsync(TimeSpan duration) => _inner.KeepOnAirAsync(duration);

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            _inner.Dispose();
        }
        finally
        {
            _lease.Dispose();
        }
    }
}
