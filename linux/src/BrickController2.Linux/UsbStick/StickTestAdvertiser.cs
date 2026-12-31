// StickTestAdvertiser: drives advertising sets of the stick directly, independent of the BrickController2 devices (MCP tool usb_stick_test_advertise).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// An error of a stick operation that the caller can report with a stable code (no_stick, no_free_set, invalid_argument, not_running,
/// stick_error, flash_failed, ...).
/// </summary>
public sealed class StickToolException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="code">Stable machine readable code.</param>
    /// <param name="message">Explanation for a person.</param>
    public StickToolException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>
    /// Stable machine readable code.
    /// </summary>
    public string Code { get; }
}

/// <summary>
/// Arguments of a test advertisement.
/// </summary>
/// <param name="ManufacturerId">Company id of the manufacturer data.</param>
/// <param name="Data">Manufacturer data (at most 24 bytes with the AD flags field, 27 without).</param>
/// <param name="IntervalUnits">Advertising interval in 0.625 ms units; null = 32 (20 ms).</param>
/// <param name="TxPowerDbm">TX power in dBm (127 = maximum); null = 127.</param>
/// <param name="Pdu">0 = ADV_IND, 1 = ADV_SCAN_IND, 2 = ADV_NONCONN_IND.</param>
/// <param name="FlagsAd">True to add the AD flags field <c>02 01 06</c>.</param>
/// <param name="DurationMs">Stop by itself after this time; null = run until stopped.</param>
public sealed record StickTestStart(ushort ManufacturerId, byte[] Data, ushort? IntervalUnits = null, sbyte? TxPowerDbm = null, int Pdu = 0, bool FlagsAd = true, int? DurationMs = null);

/// <summary>
/// What the stick answered to a test request.
/// </summary>
/// <param name="SetId">Set id on the stick.</param>
/// <param name="AppliedTxPowerDbm">TX power the firmware applied (answer to a start), null for other requests.</param>
/// <param name="ProcessingUs">Time the firmware needed to hand an update to the controller (answer to an update), null for other requests.</param>
/// <param name="AckRttMs">Time from sending the request until its answer, measured on the host.</param>
public sealed record StickTestResult(byte SetId, int? AppliedTxPowerDbm, long? ProcessingUs, double AckRttMs);

/// <summary>
/// Starts, updates and stops test sets on the stick. The sets are reserved like the sets of devices (so a device and a test set never
/// share an id), but the frames are written here: this makes the PDU type, the flags field and the exact interval available, which the
/// devices of the host do not use. Test sets are not resumed after the stick was lost: a lost session ends them (see <see cref="Forget"/>).
/// </summary>
public sealed class StickTestAdvertiser
{
    private const ushort DefaultInterval = StickTuning.ProtocolMinInterval;
    private const sbyte DefaultTxPower = StickProtocol.TxPowerMax;

    private readonly LinuxStickService _service;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<byte, TestSet> _sets = new();

    /// <summary>
    /// Creates the advertiser.
    /// </summary>
    /// <param name="service">The stick service that owns the connection.</param>
    internal StickTestAdvertiser(LinuxStickService service)
    {
        _service = service;
    }

    /// <summary>
    /// Starts a set. Opens the stick when needed, also with the mode Off.
    /// </summary>
    /// <exception cref="StickToolException">No stick, no free set, an argument out of range or an error status of the stick.</exception>
    public async Task<StickTestResult> StartAsync(StickTestStart start)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!await _service.EnsureConnectedAsync(forceProbe: true).ConfigureAwait(false))
            {
                throw new StickToolException("no_stick", "No advertiser stick answered.");
            }

            var connection = _service.Connection;
            var info = connection.Info ?? throw new StickToolException("no_stick", "The stick is not connected.");
            var interval = start.IntervalUnits ?? DefaultInterval;
            var txPower = start.TxPowerDbm ?? DefaultTxPower;
            Validate(start, info, interval);

            var lease = connection.TryAcquireLease()
                ?? throw new StickToolException("no_free_set", $"All {info.UsableSets} sets of the stick are in use.");
            var flags = (byte)((start.FlagsAd ? StickProtocol.SetFlagsWithAdFlags : 0) | (start.Pdu << 1));
            try
            {
                var clock = Stopwatch.StartNew();
                var ack = await connection.RequestAckAsync(StickProtocol.TypeSetStart, StickFrameEncoder.SetStartPayload(lease.SetId, flags, interval, txPower, start.ManufacturerId, start.Data)).ConfigureAwait(false);
                var rtt = clock.Elapsed;
                if (ack.Status != StickStatus.Ok)
                {
                    throw new StickToolException("stick_error", $"SET_START answered {ack.Status}.");
                }

                _service.Statistics.RecordRequest(isStart: true, rtt);
                var set = new TestSet(lease, flags, interval, txPower, start.ManufacturerId, start.Data);
                _sets[lease.SetId] = set;
                if (start.DurationMs is { } duration)
                {
                    set.AutoStop = AutoStopAsync(lease.SetId, TimeSpan.FromMilliseconds(duration), set.Cancel.Token);
                }

                _service.RaiseChangedFromTest();
                return new StickTestResult(lease.SetId, ack.Extra.Length > 0 ? (sbyte)ack.Extra[0] : null, null, rtt.TotalMilliseconds);
            }
            catch
            {
                if (!_sets.ContainsKey(lease.SetId))
                {
                    lease.Dispose();
                }

                throw;
            }
        }
        catch (StickException ex)
        {
            _service.Statistics.RecordFailure();
            throw new StickToolException("stick_error", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replaces the data of a running test set (SET_UPDATE); the answer carries the processing time of the firmware.
    /// </summary>
    /// <exception cref="StickToolException">The set does not run, the data is too long or the stick answers an error.</exception>
    public async Task<StickTestResult> UpdateAsync(byte setId, ushort manufacturerId, byte[] data)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var set = _sets.GetValueOrDefault(setId) ?? throw new StickToolException("not_running", $"Test set {setId} is not running.");
            var info = _service.Connection.Info;
            var limit = (set.Flags & StickProtocol.SetFlagsWithAdFlags) != 0 ? info?.MaxDataWithFlags : info?.MaxDataNoFlags;
            if (limit is { } max && data.Length > max)
            {
                throw new StickToolException("invalid_argument", $"dataHex has {data.Length} bytes, at most {max} fit with these flags.");
            }

            var clock = Stopwatch.StartNew();
            var ack = await _service.Connection.RequestAckAsync(StickProtocol.TypeSetUpdate, StickFrameEncoder.SetUpdatePayload(setId, manufacturerId, data)).ConfigureAwait(false);
            var rtt = clock.Elapsed;
            if (ack.Status != StickStatus.Ok)
            {
                throw new StickToolException("stick_error", $"SET_UPDATE answered {ack.Status}.");
            }

            long? processing = ack.Extra.Length >= 4 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(ack.Extra) : null;
            _service.Statistics.RecordRequest(isStart: false, rtt);
            if (processing is { } us)
            {
                _service.Statistics.RecordProcessing((uint)us);
            }

            set.Update(manufacturerId, data);
            return new StickTestResult(setId, null, processing, rtt.TotalMilliseconds);
        }
        catch (StickException ex)
        {
            _service.Statistics.RecordFailure();
            throw new StickToolException("stick_error", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops one test set and frees its id.
    /// </summary>
    /// <exception cref="StickToolException">The set does not run.</exception>
    public async Task StopAsync(byte setId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_sets.ContainsKey(setId))
            {
                throw new StickToolException("not_running", $"Test set {setId} is not running.");
            }

            await StopLockedAsync(setId).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops every test set (the sets of the devices are not touched).
    /// </summary>
    /// <returns>Number of sets that were stopped.</returns>
    public async Task<int> StopAllAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var ids = _sets.Keys.ToArray();
            foreach (var id in ids)
            {
                await StopLockedAsync(id).ConfigureAwait(false);
            }

            return ids.Length;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Forgets all test sets without talking to the stick (the session ended, so the stick stopped them already).
    /// </summary>
    internal void Forget()
    {
        lock (_sets)
        {
            foreach (var set in _sets.Values)
            {
                set.Cancel.Cancel();
                set.Lease.Dispose();
            }

            _sets.Clear();
        }
    }

    /// <summary>
    /// The running test sets as they appear in the status.
    /// </summary>
    internal IReadOnlyList<StickSetInfo> Describe()
    {
        lock (_sets)
        {
            return _sets.Select(s => s.Value.Describe(s.Key)).ToList();
        }
    }

    /// <summary>
    /// SET_STOP and release of one set; the gate is held by the caller.
    /// </summary>
    private async Task StopLockedAsync(byte setId)
    {
        TestSet set;
        lock (_sets)
        {
            set = _sets[setId];
            _sets.Remove(setId);
        }

        set.Cancel.Cancel();
        try
        {
            if (_service.Connection.IsConnected)
            {
                await _service.Connection.RequestAckAsync(StickProtocol.TypeSetStop, StickFrameEncoder.SetStopPayload(setId)).ConfigureAwait(false);
            }
        }
        catch (StickException)
        {
            // stick gone or silent: it stops by itself (keep-alive)
        }
        finally
        {
            set.Lease.Dispose();
            _service.RaiseChangedFromTest();
        }
    }

    /// <summary>
    /// Stops a set after its duration (unless it was stopped earlier).
    /// </summary>
    private async Task AutoStopAsync(byte setId, TimeSpan duration, CancellationToken cancelled)
    {
        try
        {
            await Task.Delay(duration, cancelled).ConfigureAwait(false);
            await _gate.WaitAsync(cancelled).ConfigureAwait(false);
            try
            {
                if (_sets.ContainsKey(setId))
                {
                    await StopLockedAsync(setId).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // stopped by hand first
        }
    }

    /// <summary>
    /// Checks the arguments against the limits of the stick.
    /// </summary>
    private static void Validate(StickTestStart start, StickInfo info, ushort interval)
    {
        if (interval < info.MinInterval || interval > info.MaxInterval)
        {
            throw new StickToolException("invalid_argument", $"intervalUnits must be between {info.MinInterval} and {info.MaxInterval} (0.625 ms units).");
        }

        if (start.Pdu is < 0 or > 2)
        {
            throw new StickToolException("invalid_argument", "pdu must be 0 (ADV_IND), 1 (ADV_SCAN_IND) or 2 (ADV_NONCONN_IND).");
        }

        var max = start.FlagsAd ? info.MaxDataWithFlags : info.MaxDataNoFlags;
        if (start.Data.Length > max)
        {
            throw new StickToolException("invalid_argument", $"dataHex has {start.Data.Length} bytes, at most {max} fit {(start.FlagsAd ? "with" : "without")} the flags field.");
        }

        if (start.DurationMs is <= 0)
        {
            throw new StickToolException("invalid_argument", "durationMs must be positive.");
        }
    }

    /// <summary>
    /// One running test set.
    /// </summary>
    private sealed class TestSet
    {
        private readonly object _lock = new();
        private ushort _manufacturerId;
        private int _length;

        public TestSet(StickSetLease lease, byte flags, ushort interval, sbyte txPower, ushort manufacturerId, byte[] data)
        {
            Lease = lease;
            Flags = flags;
            Interval = interval;
            TxPower = txPower;
            _manufacturerId = manufacturerId;
            _length = data.Length;
        }

        public StickSetLease Lease { get; }

        public byte Flags { get; }

        public ushort Interval { get; }

        public sbyte TxPower { get; }

        public CancellationTokenSource Cancel { get; } = new();

        public Task? AutoStop { get; set; }

        public void Update(ushort manufacturerId, byte[] data)
        {
            lock (_lock)
            {
                _manufacturerId = manufacturerId;
                _length = data.Length;
            }
        }

        public StickSetInfo Describe(byte setId)
        {
            lock (_lock)
            {
                return new StickSetInfo(setId, "test", Interval, TxPower, _manufacturerId, _length, true);
            }
        }
    }
}
