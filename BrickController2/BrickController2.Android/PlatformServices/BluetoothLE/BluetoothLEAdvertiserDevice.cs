using System;
using System.Threading.Tasks;
using Android.Bluetooth.LE;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

namespace BrickController2.Droid.PlatformServices.BluetoothLE;

/// <summary>
/// Android implementation of <see cref="IBluetoothLEAdvertiserDevice"/>.
/// Thin facade over the advertising set slot that does the actual work.
/// </summary>
internal class BluetoothLEAdvertiserDevice(BluetoothLeAdvertiser advertiser, ILogger logger) : IBluetoothLEAdvertiserDevice
{
    /// <summary>
    /// Minimum spacing between two updates of the advertised data.
    /// An update faster than the advertising interval cannot reach the air anyway, so 20 ms is far
    /// below the useful limit while still keeping the command rate to the controller at 50 per second.
    /// </summary>
    private static readonly TimeSpan UpdatePacing = TimeSpan.FromMilliseconds(20);

    private readonly AdvertisingSetSlot _slot = new(advertiser, logger);

    /// <inheritdoc />
    public TimeSpan MinUpdateInterval => UpdatePacing;

    /// <inheritdoc />
    public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
        => _slot.StartAsync(advertisingIterval, txPowerLevel, manufacturerId, rawData);

    /// <inheritdoc />
    public Task StopAdvertiseAsync() => _slot.StopAsync();

    /// <inheritdoc />
    public Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
        => _slot.UpdateAsync(manufacturerId, rawData);

    /// <inheritdoc />
    public void Dispose() => _slot.Dispose();
}
