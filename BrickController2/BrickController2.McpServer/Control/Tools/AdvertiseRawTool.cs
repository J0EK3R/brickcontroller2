// Tool advertise_raw: advertises free manufacturer data for a bounded time.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control.Raw;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Advertises raw manufacturer data (for hubs that are driven by advertising telegrams) through the BLE service, so the
/// start, update and stop show up in <c>get_ble_traffic</c>. Same safety model as <c>send_raw</c>: both switches, a bounded
/// lease that ends by itself, one advertisement at a time, a rate limit and an audit trail. No device or profile is involved,
/// so the content is limited only by size (24 bytes fit into a legacy advertisement next to the flags and the company id).
/// </summary>
public sealed class AdvertiseRawTool : ControlToolBase
{
    /// <summary>
    /// Largest data size: 31 bytes legacy payload - 3 (flags) - 2 (AD header) - 2 (company id).
    /// </summary>
    public const int MaxDataBytes = 24;

    private static readonly string[] Properties = ["manufacturerId", "hex", "durationMs", "interval", "txPower", "stopHex", "stopMs"];
    private readonly RawAdvertiser _advertiser;
    private readonly BleTrafficBuffer _traffic;
    private readonly ControlAudit _audit;
    private readonly KeyedRateLimit _calls;
    private readonly KeyedRateLimit _bytes;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public AdvertiseRawTool(
        ControlGate gate,
        IDeviceManager devices,
        ControlSession session,
        RawAdvertiser advertiser,
        BleTrafficBuffer traffic,
        ControlAudit audit,
        TimeProvider time)
        : base(gate, devices, session)
    {
        _advertiser = advertiser;
        _traffic = traffic;
        _audit = audit;
        _calls = new KeyedRateLimit(() => new TokenBucket(time, 5, 5));
        _bytes = new KeyedRateLimit(() => new TokenBucket(time, 512, 512));
    }

    /// <inheritdoc />
    public override string Name => "advertise_raw";

    /// <inheritdoc />
    public override string Description =>
        "Advertises raw BLE manufacturer data (needs 'allow control' AND 'allow raw send'), e.g. to probe hubs that are driven by advertising telegrams. "
        + "manufacturerId 0..65535, hex 1..24 bytes, advertised for durationMs (100..10000, default 1000); then it stops by itself. "
        + "Optional stopHex is advertised for stopMs (100..5000, default 500) afterwards and whenever the advertisement is ended early (stop_all, switches off, sleep). "
        + "The bytes are sent exactly as given: nothing is converted for the advertising type of the shaper (payloads of MouldKing, JieStar, CaDA and PowerBox devices depend on the header offset, see advertising_shaper). "
        + "Only one advertisement at a time (advertise_busy), 5 calls/s. 'Started' only means the platform accepted the call: Android reports no advertising errors, "
        + "so check with a scanner. The app's own advertising devices are not detected and can collide on air; Android may run out of advertising sets silently.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["manufacturerId", "hex"],
        ("manufacturerId", ControlSchema.Integer("Company id of the manufacturer data field.", 0, 65535)),
        ("hex", ControlSchema.Text("Manufacturer data as hex bytes (spaces, colons and 0x allowed), 1..24 bytes.", 256)),
        ("durationMs", ControlSchema.Integer("How long hex is advertised.", 100, 10000, 1000)),
        ("interval", EnumText("Advertising interval (default Min = fastest).", typeof(AdvertisingInterval))),
        ("txPower", EnumText("Transmit power (default Max).", typeof(TxPowerLevel))),
        ("stopHex", ControlSchema.Text("Optional stop telegram, same rules as hex; advertised after durationMs and when the advertisement is ended early.", 256)),
        ("stopMs", ControlSchema.Integer("How long stopHex is advertised (only with stopHex).", 100, 5000, 500)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireRaw();
        var request = Parse(ControlArgs.From(arguments, Properties));
        EnforceRateLimits(request);

        var cursor = _traffic.Entries.NextSeq;
        var expires = await _advertiser.StartAsync(request, Session.CheckAdvertiseAllowed, cancellationToken);
        return Describe(request, expires, cursor);
    }

    // Validates every argument; nothing is started when one of them is wrong.
    private AdvertiseRequest Parse(ControlArgs args)
    {
        if (!args.Has("manufacturerId"))
        {
            throw new McpArgumentException("Argument 'manufacturerId' is required.");
        }

        var manufacturerId = args.GetInt("manufacturerId", 0, 0, ushort.MaxValue);
        var durationMs = args.GetInt("durationMs", 1000, 100, 10000);
        var interval = ParseEnum(args, "interval", AdvertisingInterval.Min);
        var txPower = ParseEnum(args, "txPower", TxPowerLevel.Max);
        var data = DecodeData(args.GetRequiredString("hex"), "hex");
        var stopData = args.Has("stopHex") ? DecodeData(args.GetRequiredString("stopHex"), "stopHex") : null;
        if (stopData is null && args.Has("stopMs"))
        {
            throw new McpArgumentException("Argument 'stopMs' is only allowed together with 'stopHex'.");
        }

        var stopMs = args.GetInt("stopMs", 500, 100, 5000);
        return new AdvertiseRequest((ushort)manufacturerId, data, interval, txPower, TimeSpan.FromMilliseconds(durationMs), stopData, TimeSpan.FromMilliseconds(stopMs));
    }

    // Names only (case-insensitive): a number would silently select an undocumented value.
    private static T ParseEnum<T>(ControlArgs args, string name, T defaultValue) where T : struct, Enum
    {
        var text = args.GetString(name);
        if (text is null)
        {
            return defaultValue;
        }

        var match = Enum.GetNames<T>().FirstOrDefault(n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
        return match is null
            ? throw new McpArgumentException($"Argument '{name}' must be one of {string.Join(", ", Enum.GetNames<T>())}.")
            : Enum.Parse<T>(match);
    }

    // Hex decoding and the size limit; a rejected payload is audited.
    private byte[] DecodeData(string hex, string argument)
    {
        try
        {
            var data = RawPayload.FromHex(hex);
            if (data.Length == 0)
            {
                throw new RawPolicyException(ControlErrors.MalformedTelegram, $"Argument '{argument}' contains no bytes.");
            }

            return data.Length > MaxDataBytes
                ? throw new RawPolicyException(ControlErrors.PayloadTooLarge, $"Argument '{argument}' has {data.Length} bytes; at most {MaxDataBytes} fit into an advertisement.")
                : data;
        }
        catch (RawPolicyException ex)
        {
            _audit.Warning($"advertise denied code={ex.Code}: {ex.Message}");
            throw ControlErrors.Make(ex.Code, ex.Message);
        }
    }

    // Checked after validation and before any BLE call.
    private void EnforceRateLimits(AdvertiseRequest request)
    {
        var size = request.Data.Length + (request.StopData?.Length ?? 0);
        var retry = 0;
        if (!_calls.TryTake("advertise", 1, out retry) || !_bytes.TryTake("advertise", size, out retry))
        {
            _audit.Warning("rate limited advertise");
            throw ControlErrors.Make(ControlErrors.RateLimited, $"At most 5 advertise calls and 512 bytes per second; retryAfterMs={Math.Max(retry, 0)}.");
        }
    }

    private JsonObject Describe(AdvertiseRequest request, DateTimeOffset expires, long cursor) => new()
    {
        ["manufacturerId"] = (int)request.ManufacturerId,
        ["hex"] = Convert.ToHexString(request.Data),
        ["length"] = request.Data.Length,
        ["interval"] = request.Interval.ToString(),
        ["txPower"] = request.TxPower.ToString(),
        ["durationMs"] = (int)request.Duration.TotalMilliseconds,
        ["stopHex"] = request.StopData is null ? null : Convert.ToHexString(request.StopData),
        ["stopMs"] = request.StopData is null ? null : (int)request.StopDuration.TotalMilliseconds,
        ["expiresAt"] = ToolJson.Timestamp(expires),
        ["trafficCursor"] = cursor,
        ["note"] = "started = the platform accepted the call; Android does not report advertising errors, check with a scanner.",
    };

    private static JsonObject EnumText(string description, Type enumType)
    {
        var schema = ControlSchema.Text(description + " One of " + string.Join(", ", Enum.GetNames(enumType)) + ".");
        schema["enum"] = new JsonArray(Enum.GetNames(enumType).Select(n => (JsonNode)n).ToArray());
        return schema;
    }
}
