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
        if (!StickPayloadNormalizer.TryNormalize(manufacturerId, rawData, out var data))
        {
            _logger.LogError("USB stick: payload of {Length} bytes does not fit (max {Max}), update ignored", rawData.Length, StickProtocol.MaxDataWithFlags);
            return;
        }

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
        if (!StickPayloadNormalizer.TryNormalize(manufacturerId, rawData, out var data))
        {
            _logger.LogError("USB stick: payload of {Length} bytes does not fit (max {Max}), not advertising", rawData.Length, StickProtocol.MaxDataWithFlags);
            return;
        }

        WarnAboutFlagsOnce(manufacturerId, data);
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
            _running = true;
        }

        var clock = Stopwatch.StartNew();
        await _lease.StartAsync(interval, txPower, manufacturerId, data).ConfigureAwait(false);
        _statistics.RecordRequest(isStart: true, clock.Elapsed);
    }

    /// <summary>
    /// Set once the warning about the Flags field of the stick was logged (once per process, not per device).
    /// </summary>
    private static int _flagsWarned;

    /// <summary>
    /// The stick starts every set with an AD Flags field, which puts the manufacturer data at PDU byte 15. The platform services of
    /// the Linux host whiten the telegrams of MouldKing, JieStar, PowerBox and CaDA Rev1 for byte 12 (no Flags field), so these
    /// devices will not react through the stick. Only CaDA Rev2 is not position dependent. Logged once.
    /// </summary>
    private void WarnAboutFlagsOnce(ushort manufacturerId, byte[] data)
    {
        if (AdvertisingKinds.Of(manufacturerId, data) == AdvertisingKind.NonConnectable && Interlocked.Exchange(ref _flagsWarned, 1) == 0)
        {
            _logger.LogWarning("USB stick: the stick adds an AD Flags field to every set, but the telegram of this device is whitened for a PDU without one (manufacturer data at byte 12); the device will probably not react. Use UsbAdvertiser=Off for these devices (see docs/usb-stick.md)");
        }
    }
}
