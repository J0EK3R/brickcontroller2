// LinuxStickAdvertiserDevice: IBluetoothLEAdvertiserDevice that advertises through one set of the USB stick.
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// What a device holds on the stick right now (for the status of the stick).
/// </summary>
/// <param name="SetId">Set id on the stick.</param>
/// <param name="Owner">Name of the owner, "device" for the advertising devices of the host.</param>
/// <param name="IntervalUnits">Interval in 0.625 ms units, 0 before the first start.</param>
/// <param name="TxPowerDbm">Requested TX power (127 = maximum).</param>
/// <param name="ManufacturerId">Company id of the last payload.</param>
/// <param name="DataLength">Length of the last payload.</param>
/// <param name="Running">True while the device wants the set on air.</param>
public sealed record StickSetInfo(byte SetId, string Owner, ushort IntervalUnits, sbyte TxPowerDbm, ushort ManufacturerId, int DataLength, bool Running);

/// <summary>
/// The advertiser of one BrickController2 device on the stick. Like the Windows <c>StickAdvertiserDevice</c> it maps start, update
/// and stop to the set of a <see cref="StickSetLease"/> (the lease also resumes the set after the stick was unplugged and plugged
/// in again), but it applies the <see cref="StickTuning"/> overrides of the host and measures the round trips.
/// </summary>
public sealed class LinuxStickAdvertiserDevice : IBluetoothLEAdvertiserDevice
{
    private readonly StickSetLease _lease;
    private readonly Func<StickTuning> _tuning;
    private readonly StickStatistics _statistics;
    private readonly Action<LinuxStickAdvertiserDevice> _released;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    // what the device last asked for, kept so that a restart can apply new tuning
    private AdvertisingInterval _requestedInterval;
    private TxPowerLevel _requestedTxPower;
    private ushort _manufacturerId;
    private byte[] _data = [];
    private bool _adFlags;
    private ushort _intervalUnits;
    private sbyte _txPower;
    private bool _running;
    private int _disposed;

    /// <summary>
    /// Creates the device.
    /// </summary>
    /// <param name="lease">The reserved set of the stick.</param>
    /// <param name="tuning">Returns the current tuning overrides.</param>
    /// <param name="statistics">Receives the round trip times.</param>
    /// <param name="released">Called once when the device is disposed.</param>
    /// <param name="logger">Logger.</param>
    internal LinuxStickAdvertiserDevice(StickSetLease lease, Func<StickTuning> tuning, StickStatistics statistics, Action<LinuxStickAdvertiserDevice> released, ILogger logger)
    {
        _lease = lease;
        _tuning = tuning;
        _statistics = statistics;
        _released = released;
        _logger = logger;
    }

    /// <summary>
    /// Set id on the stick.
    /// </summary>
    public byte SetId => _lease.SetId;

    /// <summary>
    /// The state of the set as the status of the stick shows it.
    /// </summary>
    public StickSetInfo Describe()
    {
        lock (_lock)
        {
            return new StickSetInfo(_lease.SetId, "device", _intervalUnits, _txPower, _manufacturerId, _data.Length, _running);
        }
    }

    /// <inheritdoc />
    public async Task StartAdvertiseAsync(AdvertisingInterval advertisingIterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        lock (_lock)
        {
            _requestedInterval = advertisingIterval;
            _requestedTxPower = txPowerLevel;
        }

        await StartCoreAsync(manufacturerId, rawData).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateAdvertisedDataAsync(ushort manufacturerId, byte[] rawData)
    {
        var adFlags = AdvertisingKinds.Of(manufacturerId, rawData) == AdvertisingKind.Connectable;
        if (!FitsIntoSet(rawData, adFlags))
        {
            _logger.LogError("USB stick: payload of {Length} bytes does not fit (max {Max}), update ignored", rawData.Length, MaxData(adFlags));
            return;
        }

        bool flagsChanged;
        lock (_lock)
        {
            // the AD flags field is fixed at SET_START: a telegram of another kind needs a new set start
            flagsChanged = _running && adFlags != _adFlags;
        }

        if (flagsChanged)
        {
            await _lease.StopAsync().ConfigureAwait(false);
            await StartCoreAsync(manufacturerId, rawData).ConfigureAwait(false);
            return;
        }

        var data = (byte[])rawData.Clone();
        lock (_lock)
        {
            _manufacturerId = manufacturerId;
            _data = data;
        }

        var clock = Stopwatch.StartNew();
        await _lease.UpdateAsync(manufacturerId, data).ConfigureAwait(false);
        _statistics.RecordRequest(isStart: false, clock.Elapsed);
    }

    /// <inheritdoc />
    public async Task StopAdvertiseAsync()
    {
        lock (_lock)
        {
            _running = false;
        }

        await _lease.StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the set and starts it again with the current tuning (an interval or TX power change only takes effect at a start).
    /// Does nothing while the device does not advertise.
    /// </summary>
    public async Task RestartAsync()
    {
        ushort manufacturerId;
        byte[] data;
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            manufacturerId = _manufacturerId;
            data = _data;
        }

        await _lease.StopAsync().ConfigureAwait(false);
        await StartCoreAsync(manufacturerId, data).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the set and releases the set id for other devices.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _released(this);
            _lease.Dispose();
        }
    }

    /// <summary>
    /// Sends SET_START with the interval and TX power of the device, replaced by the tuning where one is set.
    /// </summary>
    private async Task StartCoreAsync(ushort manufacturerId, byte[] rawData)
    {
        // Same rule as the kernel advertiser and the Android shaper: no Flags field for the whitened telegrams (manufacturer data at
        // PDU byte 12), a Flags field only for the telegrams that need one (CaDA Rev2, PDU byte 15).
        var adFlags = AdvertisingKinds.Of(manufacturerId, rawData) == AdvertisingKind.Connectable;
        if (!FitsIntoSet(rawData, adFlags))
        {
            _logger.LogError("USB stick: payload of {Length} bytes does not fit (max {Max}), not advertising", rawData.Length, MaxData(adFlags));
            return;
        }

        var data = (byte[])rawData.Clone();
        _logger.LogDebug("USB stick set {SetId}: flags={AdFlags}, data at PDU byte {Position}", _lease.SetId, adFlags, adFlags ? AdvertisingHeaderOffset.WithFlags : AdvertisingHeaderOffset.WithoutFlags);
        var tuning = _tuning();
        ushort interval;
        sbyte txPower;
        lock (_lock)
        {
            interval = tuning.IntervalUnits ?? StickParameterMapper.ToInterval(_requestedInterval);
            txPower = tuning.TxPowerDbm ?? StickParameterMapper.ToTxPower(_requestedTxPower);
            interval = StickParameterMapper.ClampInterval(interval, _lease.Info);
            _intervalUnits = interval;
            _txPower = txPower;
            _manufacturerId = manufacturerId;
            _data = data;
            _adFlags = adFlags;
            _running = true;
        }

        var clock = Stopwatch.StartNew();
        await _lease.StartAsync(interval, txPower, manufacturerId, data, adFlags).ConfigureAwait(false);
        _statistics.RecordRequest(isStart: true, clock.Elapsed);
    }

    /// <summary>
    /// Longest manufacturer data a set can carry (limits of the stick, 24 with and 27 without the Flags field).
    /// </summary>
    private int MaxData(bool adFlags)
    {
        var info = _lease.Info;
        return adFlags
            ? info?.MaxDataWithFlags ?? StickProtocol.MaxDataWithFlags
            : info?.MaxDataNoFlags ?? StickProtocol.MaxDataNoFlags;
    }

    /// <summary>
    /// True when the data fits into a set with or without the Flags field.
    /// </summary>
    private bool FitsIntoSet(byte[] data, bool adFlags) => data.Length <= MaxData(adFlags);
}
