// Tool calibrate_output: sets the centre of a servo channel like the channel setup page does.
using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Calibrates one servo channel of a device connected with <c>connect_device</c>: <c>auto</c> makes the current shaft
/// position the centre (<c>Device.AutoCalibrateOutputAsync</c>), <c>reset</c> moves to a base angle and makes it the centre
/// (<c>Device.ResetOutputAsync</c>, value = angle / 180). It works through the generic device API only. The call runs on the
/// calling thread and refuses while the device is driven (set_output lease, raw hold), so it never stops motion implicitly.
/// </summary>
public sealed class CalibrateOutputTool : ControlToolBase
{
    private const int DefaultTimeoutMs = 10000;
    private static readonly string[] Properties = ["deviceId", "channel", "action", "baseAngle", "timeoutMs"];

    private readonly OutputLeaseManager _leases;
    private readonly RawSender _raw;
    private readonly CalibrationGuard _guard;
    private readonly ControlAudit _audit;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public CalibrateOutputTool(ControlGate gate, IDeviceManager devices, ControlSession session, OutputLeaseManager leases, RawSender raw, CalibrationGuard guard, ControlAudit audit, TimeProvider time)
        : base(gate, devices, session)
    {
        _leases = leases;
        _raw = raw;
        _guard = guard;
        _audit = audit;
        _time = time;
    }

    /// <inheritdoc />
    public override string Name => "calibrate_output";

    /// <inheritdoc />
    public override string Description =>
        "Calibrates a servo channel of a device connected with connect_device (needs 'allow control'), like the channel setup page. action 'auto' (default): the current "
        + "shaft position becomes the centre. action 'reset': move to baseAngle (-180..180, default = servoBaseAngle of the connection) and make it the centre. The channel must be "
        + "a servo channel of the connection. Refused with device_busy while a set_output lease or raw hold runs (set_output 0 / stop_all first) and with device_in_use when the app "
        + "uses the device. The answer has success, baseAngle and previousBaseAngle; the centre is not stored in any creation (connect again with servoBaseAngle=baseAngle to keep it).";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema()
    {
        var action = ControlSchema.Text("auto = current position becomes the centre; reset = move to baseAngle and make it the centre.");
        action["enum"] = new JsonArray("auto", "reset");
        action["default"] = "auto";
        return ControlSchema.Object(
            ["deviceId", "channel"],
            ("deviceId", ControlSchema.Text("Device id from list_devices.")),
            ("channel", ControlSchema.Integer("Servo channel number (0-based, as in connect_device).", 0, 15)),
            ("action", action),
            ("baseAngle", ControlSchema.Integer("Only with action reset: angle in degrees (default: servoBaseAngle of the connection).", -180, 180)),
            ("timeoutMs", ControlSchema.Integer("Longest wait for the device.", 1000, 30000, DefaultTimeoutMs)));
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var request = ParseRequest(arguments);
        var device = FindDevice(request.DeviceId);
        var setup = CheckPreconditions(device, request);
        var inUse = await Session.DevicesInUseAsync(cancellationToken);
        if (inUse.Contains(device.Id))
        {
            throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is open on a page or used by a creation in the app.");
        }

        // No await between the busy check and taking the mark, so two calls cannot both pass.
        RequireQuiet(device);
        using var mark = _guard.TryBegin(device.Id)
            ?? throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being calibrated by another call.");
        return await RunAsync(device, request, setup, cancellationToken);
    }

    // Validates the arguments (nothing is looked up yet).
    private static Request ParseRequest(ToolArguments arguments)
    {
        var args = ControlArgs.From(arguments, Properties);
        var deviceId = args.GetRequiredString("deviceId");
        if (!args.Has("channel"))
        {
            throw new McpArgumentException("Argument 'channel' is required.");
        }

        var channel = args.GetInt("channel", 0, 0, 15);
        var action = args.GetString("action") ?? "auto";
        if (action is not ("auto" or "reset"))
        {
            throw new McpArgumentException("Argument 'action' must be 'auto' or 'reset'.");
        }

        if (action == "auto" && args.Has("baseAngle"))
        {
            throw new McpArgumentException("Argument 'baseAngle' is only allowed with action 'reset'.");
        }

        var baseAngle = args.Has("baseAngle") ? args.GetInt("baseAngle", 0, -180, 180) : (int?)null;
        return new Request(deviceId, channel, action == "reset", baseAngle, args.GetInt("timeoutMs", DefaultTimeoutMs, 1000, 30000));
    }

    // State, ownership, servo plan and capability; no device call. Returns the plan entry of the channel.
    private ChannelSetup CheckPreconditions(Device device, Request request)
    {
        if (device.DeviceState is DeviceState.Connecting or DeviceState.Disconnecting)
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is {device.DeviceState}; try again in a moment.");
        }

        var entry = RequireOwnedConnection(device);
        if (request.Channel >= device.NumberOfChannels)
        {
            throw new McpArgumentException($"Channel {request.Channel} does not exist (the device has {device.NumberOfChannels} channels).");
        }

        var setup = entry.Plan.Channels.FirstOrDefault(c => c.Channel == request.Channel && c.Kind == ChannelKind.Servo)
            ?? throw ControlErrors.Make(ControlErrors.Unsupported, $"Channel {request.Channel} is not a servo channel of this connection; use connect_device with channels:[{{channel:{request.Channel}, type:\"servo\"}}].");
        var supported = request.Reset ? device.CanResetOutput(request.Channel) : device.CanAutoCalibrateOutput(request.Channel);
        return supported
            ? setup
            : throw ControlErrors.Make(ControlErrors.Unsupported, $"Device type {device.DeviceType} cannot {(request.Reset ? "reset" : "auto calibrate")} channel {request.Channel}.");
    }

    // The device must be quiet: no lease, no raw hold or raw operation, no other calibration.
    private void RequireQuiet(Device device)
    {
        if (_leases.GetLeases(device.Id).Count > 0 || _leases.GetRawHold(device.Id) is not null || _raw.IsBusy(device))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being driven (set_output lease or raw hold); set_output 0 or stop_all first.");
        }
    }

    // The core call with the linked token (request + own timeout), audit lines and the answer.
    private async Task<JsonObject> RunAsync(Device device, Request request, ChannelSetup setup, CancellationToken token)
    {
        var angle = request.Reset ? request.BaseAngle ?? setup.ServoBaseAngle : (int?)null;
        _audit.Info($"calibrate_output dev={device.Id} ch={request.Channel} action={(request.Reset ? "reset" : "auto")}{(angle is null ? string.Empty : $" baseAngle={angle}")}");
        var started = Stopwatch.GetTimestamp();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(request.TimeoutMs), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        try
        {
            var (success, resulting) = await CallCoreAsync(device, request.Channel, angle, linked.Token);
            var took = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _audit.Info($"calibrate_output dev={device.Id} ch={request.Channel} success={success} baseAngle={resulting} took={took}ms");
            return Describe(device, request, success, resulting, setup.ServoBaseAngle);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _audit.Warning($"calibrate_output dev={device.Id} ch={request.Channel} cancelled");
            throw ControlErrors.Make(ControlErrors.Cancelled, "The request was cancelled; the state of the centre is unknown.");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _audit.Warning($"calibrate_output dev={device.Id} ch={request.Channel} timeout after {request.TimeoutMs} ms");
            throw ControlErrors.Make(ControlErrors.CalibrateTimeout, $"No answer within {request.TimeoutMs} ms; the state of the centre is unknown (move the servo or reconnect to read it back).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _audit.Warning($"calibrate_output dev={device.Id} ch={request.Channel} failed {ex.GetType().Name}: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.CalibrateFailed, $"The device failed while calibrating channel {request.Channel}: {ex.Message}. The state of the centre is unknown.");
        }
    }

    // Auto calibrate (angle null) or reset to the angle; both with the page's value conversion.
    private static async Task<(bool Success, int BaseAngle)> CallCoreAsync(Device device, int channel, int? angle, CancellationToken token)
    {
        if (angle is null)
        {
            var (success, baseServoAngle) = await device.AutoCalibrateOutputAsync(channel, token);
            return (success, (int)(baseServoAngle * 180));
        }

        await device.ResetOutputAsync(channel, angle.Value / 180f, token);
        return (true, angle.Value);
    }

    private static JsonObject Describe(Device device, Request request, bool success, int baseAngle, int previous) => new()
    {
        ["deviceId"] = device.Id,
        ["channel"] = request.Channel,
        ["action"] = request.Reset ? "reset" : "auto",
        ["success"] = success,
        ["baseAngle"] = baseAngle,
        ["previousBaseAngle"] = previous,
        ["message"] = success
            ? $"Centre of channel {request.Channel} is set. To keep this centre, connect with servoBaseAngle={baseAngle}."
            : $"The device did not confirm the calibration of channel {request.Channel}: nothing changed, the centre is unknown.",
    };

    // The validated arguments.
    private sealed record Request(string DeviceId, int Channel, bool Reset, int? BaseAngle, int TimeoutMs);
}
