// Advertising: the advertising transport abstraction, the AD byte builder, the instance pool and the advertiser device.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// Sends advertisement data for numbered instances through one mechanism (BlueZ D-Bus or the kernel management API).
/// </summary>
public interface IAdvertisingTransport
{
    /// <summary>
    /// Name for logs and the status page.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Highest number of parallel instances this transport can hold.
    /// </summary>
    int MaxInstances { get; }

    /// <summary>
    /// Starts an instance or replaces its data (atomically where the transport can).
    /// </summary>
    /// <param name="instance">Instance number from <see cref="AdvertisingInstancePool"/>.</param>
    /// <param name="manufacturerId">Company id.</param>
    /// <param name="data">Payload after the company id.</param>
    /// <param name="interval">Requested interval class.</param>
    /// <param name="txPower">Requested TX power class.</param>
    Task SetAsync(int instance, ushort manufacturerId, byte[] data, AdvertisingInterval interval, TxPowerLevel txPower);

    /// <summary>
    /// Stops an instance.
    /// </summary>
    Task RemoveAsync(int instance);
}

/// <summary>
/// Optional capability of a transport whose instances live in the kernel and therefore outlive the process that created
/// them (the management API). BlueZ advertisements disappear with the D-Bus connection and need nothing like this.
/// </summary>
/// <remarks>
/// There is deliberately no "list the active instances": the kernel only lists the instances whose number is not above the
/// number of active instances (net/bluetooth/mgmt.c, read_adv_features), so one instance with a high number is invisible.
/// </remarks>
public interface IAdvertisingInstanceCleaner
{
    /// <summary>
    /// Sends Remove Advertising for one instance number and tells whether something was there.
    /// </summary>
    /// <param name="instance">Instance number.</param>
    /// <returns>True when an instance was removed, false when there was none (the kernel answers "invalid parameters").</returns>
    bool RemoveIfPresent(int instance);
}

/// <summary>
/// Builds the AD structure bytes of a legacy advertisement exactly like Android does, so the platform services written
/// for Android (they whiten the payload for the position it has inside the PDU) can be reused. A telegram of the
/// <see cref="AdvertisingKind.NonConnectable"/> kind (all but CaDA Rev2) is the manufacturer specific AD alone, which puts
/// the manufacturer data at PDU byte 12 (<see cref="AdvertisingHeaderOffset.WithoutFlags"/>). A telegram of the
/// <see cref="AdvertisingKind.Connectable"/> kind (CaDA Rev2, not whitened for a position) gets a flags AD (02 01 06) in
/// front of it, like on a connectable Android set.
/// </summary>
public static class AdvertisementBuilder
{
    /// <summary>
    /// Maximum size of legacy advertising data.
    /// </summary>
    public const int MaxLength = 31;

    private static readonly byte[] FlagsAd = [0x02, 0x01, 0x06];

    /// <summary>
    /// Builds the manufacturer data AD, preceded by the flags AD for telegrams of the connectable kind.
    /// </summary>
    /// <param name="manufacturerId">Company id (little endian on air).</param>
    /// <param name="data">Payload after the company id.</param>
    /// <exception cref="ArgumentException">The data does not fit into 31 bytes.</exception>
    public static byte[] Build(ushort manufacturerId, byte[] data)
    {
        // the telegram itself decides, like for the sets of the shaper
        var flags = AdvertisingKinds.Of(manufacturerId, data) == AdvertisingKind.Connectable ? FlagsAd : [];
        var total = flags.Length + 2 + 2 + data.Length; // flags + (len, type) + company id + payload
        if (total > MaxLength)
        {
            throw new ArgumentException($"Advertisement data of {total} bytes does not fit into {MaxLength} bytes (payload {data.Length} bytes).", nameof(data));
        }

        var result = new byte[total];
        flags.CopyTo(result, 0);
        var at = flags.Length;
        result[at] = (byte)(data.Length + 3); // type + company id + payload
        result[at + 1] = 0xFF;
        result[at + 2] = (byte)(manufacturerId & 0xFF);
        result[at + 3] = (byte)(manufacturerId >> 8);
        data.CopyTo(result, at + 4);
        return result;
    }
}

/// <summary>
/// Hands out advertising instance numbers. Numbers start at the top of the transport's range so they do not collide with
/// the instances bluetoothd uses itself (it takes the low numbers).
/// </summary>
public sealed class AdvertisingInstancePool
{
    private readonly object _lock = new();
    private readonly HashSet<int> _used = new();
    private int _lowest = 1;

    /// <summary>
    /// The lowest number this pool hands out (default 1). The host raises it above the instances bluetoothd holds, so the
    /// numbers of this host are exactly the range the start cleanup clears.
    /// </summary>
    public int Lowest
    {
        get
        {
            lock (_lock)
            {
                return _lowest;
            }
        }
        set
        {
            lock (_lock)
            {
                _lowest = Math.Max(1, value);
            }
        }
    }

    /// <summary>
    /// Reserves a free instance number, highest first; null when none is left.
    /// </summary>
    /// <param name="maxInstances">Highest valid number.</param>
    public int? Acquire(int maxInstances)
    {
        lock (_lock)
        {
            for (var number = maxInstances; number >= _lowest; number--)
            {
                if (_used.Add(number))
                {
                    return number;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// The numbers that are handed out right now, ascending.
    /// </summary>
    public IReadOnlyList<int> InUse()
    {
        lock (_lock)
        {
            var numbers = new List<int>(_used);
            numbers.Sort();
            return numbers;
        }
    }

    /// <summary>
    /// Returns a number to the pool.
    /// </summary>
    public void Release(int instance)
    {
        lock (_lock)
        {
            _used.Remove(instance);
        }
    }
}

/// <summary>
/// <see cref="IBluetoothLEAdvertiserDevice"/> for one vendor handler; maps start/update/stop to one transport instance.
/// Stop and dispose are idempotent.
/// </summary>
public sealed class LinuxAdvertiserDevice : IBluetoothLEAdvertiserDevice
{
    private readonly IAdvertisingTransport _transport;
    private readonly AdvertisingInstancePool _pool;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    // serialises the transport calls: a stop waits for a data command that is still running, otherwise the late command
    // re-creates the instance after it was removed and it stays on air (and its number may already belong to someone else)
    private readonly System.Threading.SemaphoreSlim _gate = new(1, 1);
    private int? _instance;
    private AdvertisingInterval _interval;
    private TxPowerLevel _txPower;

    /// <summary>
    /// Creates the advertiser.
    /// </summary>
    public LinuxAdvertiserDevice(IAdvertisingTransport transport, AdvertisingInstancePool pool, ILogger logger)
    {
        _transport = transport;
        _pool = pool;
        _logger = logger;
    }

    /// <summary>
    /// The instance number in use, or null when stopped.
    /// </summary>
    public int? Instance => _instance;

    /// <inheritdoc />
    public async Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        AdvertisementBuilder.Build(manufacturerId, rawData); // validates the size before anything is reserved
        lock (_lock)
        {
            _interval = advertisingIterval;
            _txPower = txPowerLevel;
            _instance ??= _pool.Acquire(_transport.MaxInstances)
                ?? throw new InvalidOperationException("No free advertising instance left on this adapter.");
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            int instance;
            lock (_lock)
            {
                if (_instance is not { } current)
                {
                    return; // stopped while this call waited
                }

                instance = current;
            }

            await _transport.SetAsync(instance, manufacturerId, rawData, advertisingIterval, txPowerLevel).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
    {
        AdvertisementBuilder.Build(manufacturerId, rawData);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            int instance;
            AdvertisingInterval interval;
            TxPowerLevel txPower;
            lock (_lock)
            {
                if (_instance is not { } current)
                {
                    return; // not started (or already stopped, also while this call waited): nothing to update
                }

                (instance, interval, txPower) = (current, _interval, _txPower);
            }

            await _transport.SetAsync(instance, manufacturerId, rawData, interval, txPower).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task StopAdvertiseAsync()
    {
        int? instance;
        lock (_lock)
        {
            instance = _instance;
            _instance = null;
        }

        if (instance is { } number)
        {
            await _gate.WaitAsync().ConfigureAwait(false); // let a running data command finish first
            try
            {
                await _transport.RemoveAsync(number).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stopping advertising instance {Instance} failed", number);
            }
            finally
            {
                _pool.Release(number);
                _gate.Release();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => StopAdvertiseAsync().GetAwaiter().GetResult();
}
