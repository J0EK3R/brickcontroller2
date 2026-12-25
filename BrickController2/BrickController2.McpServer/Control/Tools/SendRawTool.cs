// Tool send_raw: sends a free, validated telegram to a connected device.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Raw;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Sends telegrams through the gated BLE wrapper of the connection (so they show up in <c>get_ble_traffic</c> and can
/// never be interleaved with the device's own messages). The profile of the device type validates every byte first:
/// only complete well-formed messages with an allowed command are written, so the firmware-update command cannot be sent
/// in ascii, hex, embedded or split form. Raw drive commands get a hold: the stop telegram follows after <c>holdMs</c>.
/// </summary>
public sealed class SendRawTool : ControlToolBase
{
    private static readonly string[] Properties = ["deviceId", "ascii", "hex", "holdMs", "awaitMs", "packetSize"];
    private const int MaxResponses = 16;

    private readonly RawSender _raw;
    private readonly OutputLeaseManager _leases;
    private readonly BleTrafficBuffer _traffic;
    private readonly ControlAudit _audit;
    private readonly TimeProvider _time;
    private readonly CalibrationGuard _guard;
    private readonly KeyedRateLimit _calls;
    private readonly KeyedRateLimit _bytes;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public SendRawTool(
        ControlGate gate,
        IDeviceManager devices,
        ControlSession session,
        RawSender raw,
        OutputLeaseManager leases,
        BleTrafficBuffer traffic,
        ControlAudit audit,
        TimeProvider time,
        CalibrationGuard guard)
        : base(gate, devices, session)
    {
        _raw = raw;
        _leases = leases;
        _traffic = traffic;
        _audit = audit;
        _time = time;
        _guard = guard;
        _calls = new KeyedRateLimit(() => new TokenBucket(time, 10, 10));
        _bytes = new KeyedRateLimit(() => new TokenBucket(time, 2048, 2048));
    }

    /// <inheritdoc />
    public override string Name => "send_raw";

    /// <inheritdoc />
    public override string Description =>
        "Sends a free telegram to a connected device (needs 'allow control' AND 'allow raw send'). Only for protocol probes (reads, short drive checks); use set_output to drive. "
        + "Max 128 bytes and 4 messages per call, 10 calls/s and 2 KB/s per device. Every message must be complete and well-formed; dangerous commands (firmware update, "
        + "configuration/counter writes, session end) are blocked. A speed drive telegram (4) is followed by an automatic stop telegram after holdMs; this is not an emergency stop. "
        + "Position telegrams (3) get NO automatic stop: any later 4 message (including the stop) cancels a running position move, so send no 4 to the device while it runs. A hold armed by an earlier 4 call can still stop a later position move. "
        + "Optional packetSize (1..128, default 20) sets the bytes per BLE write: larger than 20 needs a negotiated ATT MTU, a write that is too large fails with write_failed. "
        + "Currently supported: MouldKing MKH4 (T..W telegrams).";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["deviceId"],
        ("deviceId", ControlSchema.Text("Device id from list_devices.")),
        ("ascii", ControlSchema.Text("Telegram as text, e.g. T00EW. Exactly one of ascii / hex.", 128)),
        ("hex", ControlSchema.Text("Telegram as hex bytes (spaces, colons and 0x allowed), e.g. 54 30 30 45 57.", 512)),
        ("holdMs", ControlSchema.Integer("Only for speed drive telegrams (4), not for position telegrams (3): the motor stop is sent automatically after this time.", 100, 10000, 1000)),
        ("awaitMs", ControlSchema.Integer("Collect notifications of the device for this long after sending.", 0, 2000, 0)),
        ("packetSize", ControlSchema.Integer("Bytes per BLE write (default: the device profile's size, 20). Larger than 20 needs a negotiated ATT MTU; a too large write fails with an error.", 1, 128, 20)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireRaw();
        // Read before anything is checked: a stop that begins or ends after this point refuses the drive.
        var generation = Session.StopGeneration;
        var args = ControlArgs.From(arguments, Properties);
        var device = FindDevice(args.GetRequiredString("deviceId"));
        var holdMs = args.GetInt("holdMs", 1000, 100, 10000);
        var awaitMs = args.GetInt("awaitMs", 0, 0, 2000);
        // Optional: null keeps the packet size of the device profile (20), so the default behaviour is unchanged.
        int? packetSizeArg = args.Has("packetSize") ? args.GetInt("packetSize", 0, 1, 128) : null;
        var ascii = args.GetString("ascii");
        var hex = args.GetString("hex");
        if ((ascii is null) == (hex is null))
        {
            throw new McpArgumentException("Give exactly one of 'ascii' or 'hex'.");
        }

        RequireOwnedConnection(device);
        if (_guard.IsCalibrating(device.Id))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being calibrated; try again in a moment.");
        }

        var wrapper = _raw.WrapperOf(device);
        var profile = wrapper?.Profile ?? throw ControlErrors.Make(ControlErrors.RawUnsupported, $"Device type {device.DeviceType} has no raw profile.");
        if (!wrapper.CanWriteRaw)
        {
            throw ControlErrors.Make(ControlErrors.RawUnsupported, "The connection has no raw write characteristic.");
        }

        var messages = Validate(device, profile, ascii, hex);
        EnforceRateLimits(device, messages);

        var cursor = _traffic.Entries.NextSeq;
        var (outcome, hold) = await SendExclusiveAsync(device, messages, holdMs, packetSizeArg, generation, cancellationToken);
        _audit.Info($"raw send dev={device.Id} bytes={outcome.Bytes} msgs={string.Join(",", messages.Select(m => m.Command))} hold={(hold is null ? 0 : holdMs)} hex={ShortHex(messages)}");
        ThrowOnFailure(outcome, device);

        var responses = await CollectResponsesAsync(device, cursor, awaitMs, cancellationToken);
        return Describe(device, messages, outcome, packetSizeArg ?? profile.PacketSize, holdMs, hold, responses);
    }

    // Decodes and validates; a rejected telegram is audited and nothing is written.
    private IReadOnlyList<RawMessage> Validate(Device device, IRawProfile profile, string? ascii, string? hex)
    {
        try
        {
            return profile.Validate(ascii is not null ? RawPayload.FromAscii(ascii) : RawPayload.FromHex(hex!));
        }
        catch (RawPolicyException ex)
        {
            _audit.Warning($"raw denied dev={device.Id} code={ex.Code}: {ex.Message}");
            throw ControlErrors.Make(ex.Code, ex.Message);
        }
    }

    private void EnforceRateLimits(Device device, IReadOnlyList<RawMessage> messages)
    {
        var size = messages.Sum(m => m.Bytes.Length);
        if (!_calls.TryTake(device.Id, 1, out var retry) || !_bytes.TryTake(device.Id, size, out var retryBytes))
        {
            _audit.Warning($"rate limited raw dev={device.Id}");
            throw ControlErrors.Make(ControlErrors.RateLimited, $"At most 10 raw calls and 2 KB per second and device; retryAfterMs={Math.Max(retry, 0)}.");
        }
    }

    // Check, hold and write run under the per-device raw lock, which the raw stop takes as well: a stop that finds the hold
    // is therefore always written after the drive it belongs to, and a drive is never written after a stop was ordered.
    // The hold is armed BEFORE the first byte is written, so a drive that reached the hub always has its hold.
    private async Task<(RawWriteOutcome Outcome, RawHoldInfo? Hold)> SendExclusiveAsync(Device device, IReadOnlyList<RawMessage> messages, int holdMs, int? packetSize, long generation, CancellationToken token)
    {
        using var raw = await _raw.TryLockAsync(device, TimeSpan.FromSeconds(2), token)
            ?? throw ControlErrors.Make(ControlErrors.DeviceBusy, "Another raw operation on this device did not finish; nothing was written.");

        Gate.RequireRaw();
        if (Session.CheckRawAllowed(device, generation) is { } refusal)
        {
            throw ControlErrors.Make(refusal.Code, refusal.Text);
        }

        var hasDrive = messages.Any(m => m.Kind == RawKind.Drive);
        var hold = hasDrive ? _leases.ArmRawHold(device, holdMs, reason => _ = _raw.SendStopAsync(device, reason)) : _leases.GetRawHold(device.Id);
        var outcome = await _raw.SendAsync(device, messages, token, packetSize);
        if (hasDrive && outcome.Chunks == 0)
        {
            // Nothing reached the hub: no hold needed.
            _leases.DropRawHold(device.Id);
            return (outcome, null);
        }

        if (outcome.Status == RawWriteStatus.Ok && messages.LastOrDefault(m => m.Kind is RawKind.Drive or RawKind.Stop)?.Kind == RawKind.Stop)
        {
            _leases.DropRawHold(device.Id);
            return (outcome, null);
        }

        return (outcome, hold is null ? null : _leases.GetRawHold(device.Id));
    }

    private void ThrowOnFailure(RawWriteOutcome outcome, Device device)
    {
        switch (outcome.Status)
        {
            case RawWriteStatus.Ok:
                return;
            case RawWriteStatus.Busy:
                throw ControlErrors.Make(ControlErrors.DeviceBusy, $"{outcome.Error} Nothing was written; retry shortly.");
            case RawWriteStatus.NoChannel:
                throw ControlErrors.Make(ControlErrors.RawUnsupported, outcome.Error ?? "No raw write path.");
            default:
                _audit.Error($"raw write failed dev={device.Id}: {outcome.Error}");
                throw ControlErrors.Make(
                    ControlErrors.WriteFailed,
                    $"{outcome.Error} (written chunks: {outcome.Chunks}, partial message: {outcome.Partial}). No recovery bytes were sent.");
        }
    }

    // Notifications of the device since the send started (needs the traffic capture).
    private async Task<JsonArray?> CollectResponsesAsync(Device device, long cursor, int awaitMs, CancellationToken token)
    {
        if (awaitMs <= 0 || !_traffic.IsCapturing)
        {
            return null;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(awaitMs), _time, token);
        var read = _traffic.Entries.ReadSince(cursor, MaxResponses, e =>
            e.Direction == BleDirection.Rx && e.Kind == BleKind.Notify && string.Equals(e.Address, device.Address, StringComparison.OrdinalIgnoreCase));
        return new JsonArray(read.Entries.Select(e => (JsonNode)new JsonObject
        {
            ["ts"] = ToolJson.Timestamp(e.Item.Timestamp),
            ["hex"] = ToolJson.Hex(e.Item.Data),
            ["ascii"] = RawText.Describe(e.Item.Data),
        }).ToArray());
    }

    private JsonObject Describe(Device device, IReadOnlyList<RawMessage> messages, RawWriteOutcome outcome, int packetSize, int holdMs, RawHoldInfo? hold, JsonArray? responses)
    {
        var json = new JsonObject
        {
            ["deviceId"] = device.Id,
            ["sentBytes"] = outcome.Bytes,
            ["chunks"] = outcome.Chunks,
            ["packetSize"] = packetSize,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject
            {
                ["command"] = m.Command.ToString(),
                ["kind"] = m.Kind.ToString().ToLowerInvariant(),
                ["ascii"] = m.Ascii,
            }).ToArray()),
            ["responses"] = responses,
            ["trafficCursor"] = _traffic.Entries.NextSeq,
        };
        if (hold is not null)
        {
            json["holdMs"] = holdMs;
            json["holdExpiresAt"] = ToolJson.Timestamp(hold.Deadline);
        }

        return json;
    }

    private static string ShortHex(IReadOnlyList<RawMessage> messages)
        => Convert.ToHexString(messages.SelectMany(m => m.Bytes).Take(64).ToArray());
}
