// SimulatedAdvertiserDevice: records advertised manufacturer data instead of sending it.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Linux.Simulation;

/// <summary>
/// One advertised telegram.
/// </summary>
/// <param name="ManufacturerId">Company id.</param>
/// <param name="Data">Payload after the company id.</param>
/// <param name="Time">UTC time.</param>
public sealed record SimulatedAdvertisement(ushort ManufacturerId, byte[] Data, DateTime Time);

/// <summary>
/// Simulated advertiser; keeps a bounded log of everything it was asked to advertise.
/// </summary>
public sealed class SimulatedAdvertiserDevice : IBluetoothLEAdvertiserDevice
{
    private const int MaxRecorded = 5000;
    private readonly ConcurrentQueue<SimulatedAdvertisement> _log = new();

    /// <summary>
    /// True between start and stop.
    /// </summary>
    public bool IsAdvertising { get; private set; }

    /// <summary>
    /// Snapshot of the advertised telegrams (oldest first).
    /// </summary>
    public IReadOnlyList<SimulatedAdvertisement> Log => _log.ToArray();

    /// <inheritdoc />
    public Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        IsAdvertising = true;
        Add(manufacturerId, rawData);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAdvertiseAsync()
    {
        IsAdvertising = false;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
    {
        Add(manufacturerId, rawData);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => IsAdvertising = false;

    /// <summary>
    /// Appends to the bounded log.
    /// </summary>
    private void Add(ushort manufacturerId, byte[] rawData)
    {
        _log.Enqueue(new SimulatedAdvertisement(manufacturerId, rawData.ToArray(), DateTime.UtcNow));
        while (_log.Count > MaxRecorded && _log.TryDequeue(out _))
        {
        }
    }
}
