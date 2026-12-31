// StickFirmwareFeatures: statistics and tuning requests of the stick protocol 1.2 (GET_STATS, GET_TUNING, SET_TUNING).
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// The counters the firmware keeps (STATS_RSP, 40 bytes; 60 bytes with the shaper counters of protocol 1.3).
/// </summary>
/// <param name="UptimeMs">Milliseconds since the stick booted.</param>
/// <param name="FramesRx">Valid frames received.</param>
/// <param name="ParseErrors">Corrupt frames.</param>
/// <param name="SetStarts">Accepted SET_START.</param>
/// <param name="SetUpdates">Accepted SET_UPDATE.</param>
/// <param name="BleErrors">Starts or updates that failed in the controller.</param>
/// <param name="UpdateUsLast">Processing time of the last update in microseconds.</param>
/// <param name="UpdateUsMax">Longest processing time of an update.</param>
/// <param name="UpdateUsTotal">Sum of all processing times (average = total / updates).</param>
/// <param name="GattDrops">Scan reports and notifications the stick had to drop.</param>
/// <param name="ShaperSlots">Shaper slots started (protocol 1.3, null for a 40 byte answer).</param>
/// <param name="ShaperCompletes">Slots confirmed by a completion event (1.3).</param>
/// <param name="ShaperSlotTimeouts">Slots the firmware stopped because no completion arrived in time (1.3).</param>
/// <param name="ShaperGapMsMax">Longest time a running set waited between two slots, shaped mode only (1.3).</param>
/// <param name="ShaperStopLate">Pending stops dropped after 1000 ms without full confirmation (1.3).</param>
public sealed record StickFirmwareStats(
    uint UptimeMs,
    uint FramesRx,
    uint ParseErrors,
    uint SetStarts,
    uint SetUpdates,
    uint BleErrors,
    uint UpdateUsLast,
    uint UpdateUsMax,
    uint UpdateUsTotal,
    uint GattDrops,
    uint? ShaperSlots = null,
    uint? ShaperCompletes = null,
    uint? ShaperSlotTimeouts = null,
    uint? ShaperGapMsMax = null,
    uint? ShaperStopLate = null);

/// <summary>
/// Frame layouts of protocol 1.2 (pure functions, tested against the golden vectors of the protocol document).
/// </summary>
public static class StickFirmwareCodec
{
    /// <summary>
    /// GET_STATS request type.
    /// </summary>
    public const byte TypeGetStats = 0x20;

    /// <summary>

    /// GET_TUNING request type.

    /// </summary>
    public const byte TypeGetTuning = 0x21;

    /// <summary>

    /// SET_TUNING request type.

    /// </summary>
    public const byte TypeSetTuning = 0x22;

    /// <summary>

    /// STATS_RSP response type.

    /// </summary>
    public const byte TypeStatsRsp = 0xA2;

    /// <summary>
    /// Tuning keys by name (the numbers are the keys of the protocol).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (byte Key, int Min, int Max, int Default)> Keys = new Dictionary<string, (byte, int, int, int)>
    {
        ["chanMap"] = (1, 1, 7, 7),
        ["intervalSpread"] = (2, 0, 1024, 0),
        ["updateMode"] = (3, 0, 1, 0),
        // protocol 1.3 (shaper): shaperState is read only, its range is the range of the values it reports
        ["shaperMode"] = (4, 0, 2, 1),
        ["slotEvents"] = (5, 1, 8, 2),
        ["minSends"] = (6, 1, 16, 3),
        ["maxAgeMs"] = (7, 50, 5000, 400),
        ["shaperState"] = (8, 0, 1, 0),
    };

    /// <summary>
    /// First tuning key that exists only in protocol 1.3 (the shaper keys 4 to 8).
    /// </summary>
    public const byte FirstShaperKey = 4;

    /// <summary>
    /// Name of the key the firmware only reports (SET_TUNING on it answers BAD_PARAM).
    /// </summary>
    public const string ReadOnlyKey = "shaperState";

    /// <summary>
    /// Size of the STATS_RSP payload of protocol 1.3 (the 40 byte counters plus five shaper counters).
    /// </summary>
    public const int ShaperStatsLength = 60;

    /// <summary>
    /// GET_STATS payload.
    /// </summary>
    /// <param name="reset">Zero the counters after reading.</param>
    public static byte[] StatsPayload(bool reset) => [reset ? (byte)1 : (byte)0];

    /// <summary>
    /// SET_TUNING payload (key, value as little endian int32).
    /// </summary>
    public static byte[] SetTuningPayload(byte key, int value)
    {
        var payload = new byte[5];
        payload[0] = key;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1), value);
        return payload;
    }

    /// <summary>
    /// Decodes a STATS_RSP payload.
    /// </summary>
    /// <returns>The counters, null when the payload is too short.</returns>
    public static StickFirmwareStats? DecodeStats(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 40)
        {
            return null;
        }

        // an answer to a host that announced 1.3 carries five more counters (offsets 40..56)
        var shaper = payload.Length >= ShaperStatsLength;
        return new StickFirmwareStats(
            Field(payload, 0), Field(payload, 1), Field(payload, 2), Field(payload, 3), Field(payload, 4),
            Field(payload, 5), Field(payload, 6), Field(payload, 7), Field(payload, 8), Field(payload, 9),
            shaper ? Field(payload, 10) : null, shaper ? Field(payload, 11) : null, shaper ? Field(payload, 12) : null,
            shaper ? Field(payload, 13) : null, shaper ? Field(payload, 14) : null);
    }

    // The index-th little endian uint32 of the payload.
    private static uint Field(ReadOnlySpan<byte> payload, int index) => BinaryPrimitives.ReadUInt32LittleEndian(payload[(index * 4)..]);

    /// <summary>
    /// Decodes the ACK extra of GET_TUNING / SET_TUNING (key, int32 value).
    /// </summary>
    /// <returns>The value, null when the extra is too short.</returns>
    public static int? DecodeTuningValue(ReadOnlySpan<byte> extra) => extra.Length < 5 ? null : BinaryPrimitives.ReadInt32LittleEndian(extra[1..]);
}

/// <summary>
/// Reads the counters of the firmware and changes its volatile tuning values. Works with firmware that speaks protocol 1.2 (a
/// "not_supported" error otherwise). The tuning values are lost whenever the stick restarts the session (replug, keep-alive loss).
/// </summary>
public sealed class StickFirmwareFeatures
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(500);
    private readonly LinuxStickService _service;

    /// <summary>
    /// Creates the helper.
    /// </summary>
    /// <param name="service">The stick service (connection and capabilities).</param>
    public StickFirmwareFeatures(LinuxStickService service)
    {
        _service = service;
    }

    /// <summary>
    /// True when a stick is connected and its firmware speaks protocol 1.2 or newer.
    /// </summary>
    public bool Supported => _service.Connection.Info is { ProtoMajor: 1, ProtoMinor: >= 2 } && _service.IsConnected;

    /// <summary>
    /// Reads (and optionally zeroes) the counters of the firmware.
    /// </summary>
    /// <param name="reset">Zero the counters after reading.</param>
    /// <exception cref="StickToolException">No stick, firmware too old, or no answer.</exception>
    public async Task<StickFirmwareStats> GetStatsAsync(bool reset)
    {
        var frame = await RequestAsync(StickFirmwareCodec.TypeGetStats, StickFirmwareCodec.StatsPayload(reset)).ConfigureAwait(false);
        return frame.Type == StickFirmwareCodec.TypeStatsRsp
            ? StickFirmwareCodec.DecodeStats(frame.Payload) ?? throw new StickToolException("stick_error", "The statistics answer is too short.")
            : throw Failure(frame);
    }

    /// <summary>
    /// Reads one tuning value.
    /// </summary>
    /// <param name="name">Key name, see <see cref="StickFirmwareCodec.Keys"/>.</param>
    /// <exception cref="StickToolException">No stick, firmware too old, unknown key or no answer.</exception>
    public async Task<int> GetTuningAsync(string name)
    {
        var key = KeyOf(name);
        return await TuningRequestAsync(StickFirmwareCodec.TypeGetTuning, [key]).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes one tuning value; the firmware range-checks it.
    /// </summary>
    /// <param name="name">Key name, see <see cref="StickFirmwareCodec.Keys"/>.</param>
    /// <param name="value">New value.</param>
    /// <returns>The value the firmware applied.</returns>
    /// <exception cref="StickToolException">No stick, firmware too old, unknown key, value out of range or no answer.</exception>
    public async Task<int> SetTuningAsync(string name, int value)
    {
        var key = KeyOf(name);
        var limits = StickFirmwareCodec.Keys[name];
        if (name == StickFirmwareCodec.ReadOnlyKey)
        {
            // refused here, before anything is sent: the firmware would answer BAD_PARAM anyway
            throw new StickToolException("invalid_argument", $"{name} is read only.");
        }

        if (value < limits.Min || value > limits.Max)
        {
            throw new StickToolException("invalid_argument", $"{name} must be between {limits.Min} and {limits.Max}.");
        }

        return await TuningRequestAsync(StickFirmwareCodec.TypeSetTuning, StickFirmwareCodec.SetTuningPayload(key, value)).ConfigureAwait(false);
    }

    // Key number of a name; the shaper keys 4..8 exist only on a stick that speaks protocol 1.3.
    private byte KeyOf(string name)
    {
        if (!StickFirmwareCodec.Keys.TryGetValue(name, out var key))
        {
            throw new StickToolException("invalid_argument", $"Unknown firmware tuning key '{name}'.");
        }

        if (key.Key >= StickFirmwareCodec.FirstShaperKey && _service.Connection.Info is { ProtoMinor: < 3 })
        {
            throw new StickToolException("not_supported", $"The tuning key {name} needs a stick that speaks protocol 1.3.");
        }

        return key.Key;
    }

    private async Task<int> TuningRequestAsync(byte type, byte[] payload)
    {
        var frame = await RequestAsync(type, payload).ConfigureAwait(false);
        if (StickResponseDecoder.TryDecodeAck(frame, out var ack) && ack.Status == StickStatus.Ok)
        {
            return StickFirmwareCodec.DecodeTuningValue(ack.Extra) ?? throw new StickToolException("stick_error", "The tuning answer is too short.");
        }

        throw Failure(frame);
    }

    private async Task<StickFrame> RequestAsync(byte type, byte[] payload)
    {
        if (!await _service.EnsureConnectedAsync(forceProbe: false).ConfigureAwait(false))
        {
            throw new StickToolException("no_stick", "No advertiser stick is connected.");
        }

        if (!Supported)
        {
            throw new StickToolException("not_supported", "The firmware of the stick does not support statistics and tuning (protocol 1.2 needed).");
        }

        try
        {
            return await _service.Connection.RequestOnceAsync(type, payload, RequestTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StickException ex)
        {
            throw new StickToolException("stick_error", ex.Message);
        }
    }

    private static StickToolException Failure(StickFrame frame) =>
        StickResponseDecoder.TryDecodeAck(frame, out var ack)
            ? new StickToolException(ack.Status == StickStatus.UnknownCmd ? "not_supported" : "stick_error", $"The stick answered {ack.Status}.")
            : new StickToolException("stick_error", "Unexpected answer from the stick.");
}
