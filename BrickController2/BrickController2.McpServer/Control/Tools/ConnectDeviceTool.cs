// Tool connect_device: connects a device and optionally configures its channels.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control.Raw;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Connects a disconnected device through the UI thread (like the pages do) and registers the connection as owned by MCP.
/// Refuses devices that a page or the player uses and devices that are connected by the app. Synchronous: one request
/// lasts up to <c>timeoutMs</c> (maximum 25 s, below the 30 s HTTP limit).
/// </summary>
public sealed class ConnectDeviceTool : ControlToolBase
{
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(8);
    private static readonly string[] Properties = ["deviceId", "channels", "requestInfo", "timeoutMs"];
    private static readonly string[] ChannelProperties = ["channel", "type", "maxServoAngle", "servoBaseAngle"];

    private readonly ConnectionRegistry _registry;
    private readonly ControlAudit _audit;
    private readonly TimeProvider _time;
    private readonly IConnectFailureExplainer? _explainer;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="explainer">Optional platform seam that names the reason of a failed connect (null: generic error).</param>
    public ConnectDeviceTool(ControlGate gate, IDeviceManager devices, ControlSession session, ConnectionRegistry registry, ControlAudit audit, TimeProvider time, IConnectFailureExplainer? explainer = null)
        : base(gate, devices, session)
    {
        _registry = registry;
        _audit = audit;
        _time = time;
        _explainer = explainer;
    }

    /// <inheritdoc />
    public override string Name => "connect_device";

    /// <inheritdoc />
    public override string Description =>
        "Connects a device (needs 'allow control'). Optional channel configuration (servo mode, max angle, base angle). "
        + "The max angle may go up to the limit of the channel (180 degrees; the MKH4.0 up to 360000 degrees = 1000 turns); a large angle is a long move and the motor runs on to its target if the link is lost. Refused with device_in_use when "
        + "the user has the device open on a page, a creation uses it or the app connected it (navigate home closes the pages so they release the device); a repeated call on an MCP connection is idempotent. "
        + "Synchronous, up to timeoutMs (max 25000; the MKH4 needs a few seconds, a servo channel up to 3 s more). "
        + "A connect_failed error ends with the reason when the platform knows one (Linux host: every set of the USB stick is in use, with the hint what to do).";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["deviceId"],
        ("deviceId", ControlSchema.Text("Device id from list_devices.")),
        ("channels", ControlSchema.Array(
            "Optional channel configuration (like a creation's controller action).",
            ControlSchema.Object(
                ["channel"],
                ("channel", ControlSchema.Integer("Channel number.", 0, 15)),
                ("type", Schema.String("Channel type (default motor).", "motor", "servo")),
                ("maxServoAngle", ControlSchema.Integer("Servo range in degrees (default 90). The largest allowed value is the limit of the channel: 180 for every device except the MKH4.0 (360000 = 1000 turns); a larger value is refused with an ARG error naming the limit.", 1, int.MaxValue, 90)),
                ("servoBaseAngle", ControlSchema.Integer("Servo base angle in degrees (default 0).", -180, 180, 0))),
            0,
            16)),
        ("requestInfo", ControlSchema.Boolean("Read firmware/hardware version after connecting.", true)),
        ("timeoutMs", ControlSchema.Integer("Connect timeout in milliseconds.", 1000, 25000, 20000)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var args = ControlArgs.From(arguments, Properties);
        var device = FindDevice(args.GetRequiredString("deviceId"));
        var plan = ParsePlan(args, device);
        var requestInfo = args.GetBool("requestInfo", true);
        var timeoutMs = args.GetInt("timeoutMs", 20000, 1000, 25000);

        if (!device.HasOutputChannel)
        {
            throw ControlErrors.Make(ControlErrors.Unsupported, $"Device '{device.Id}' has no output channels.");
        }

        var existing = await CheckOwnershipAsync(device, cancellationToken);
        if (existing is not null)
        {
            return Describe(device, existing.Plan, alreadyConnected: true, channelsIgnored: args.Has("channels") && !SamePlan(existing.Plan, plan), TimeSpan.Zero);
        }

        // Registered for the whole connect, adopt and clean-up: disconnect_device cancels it through the scope token and
        // waits until the scope is disposed, so it never overtakes a connect that is still running.
        using var running = Session.BeginConnect(device, cancellationToken);
        var token = running.Token;
        var started = _time.GetTimestamp();
        var failure = await ConnectAsync(device, plan, requestInfo, timeoutMs, token);
        var elapsed = _time.GetElapsedTime(started);
        _audit.Info($"connect dev={device.Id} owner=mcp channels={plan.Channels.Count} result={(failure is null ? "ok" : "error")} ({(int)elapsed.TotalMilliseconds} ms)");
        if (failure is not null)
        {
            throw failure;
        }

        return await AdoptAsync(device, plan, elapsed, token);
    }

    // Registers the connection, then re-checks everything that may have changed while the connect was running. Adopting
    // first means every stop path sees the entry; checking afterwards means a stop that ran earlier is noticed here (the
    // switches change before their stop handlers run). No window leaves an MCP-owned connection behind.
    private async Task<JsonObject> AdoptAsync(Device device, ChannelPlan plan, TimeSpan elapsed, CancellationToken token)
    {
        Session.Adopt(device, plan);
        McpToolException? failure = null;
        if (Session.CheckActive() is { } inactive)
        {
            failure = ControlErrors.Make(inactive.Code, $"{inactive.Text} The device was connected but is released again.");
        }
        else if (token.IsCancellationRequested)
        {
            failure = ControlErrors.Make(ControlErrors.Cancelled, "The request ended while connecting; the device is released again.");
        }

        if (failure is not null)
        {
            _audit.Warning($"connect dev={device.Id} result=released ({failure.Message})");
            await Session.ReleaseAsync(device, "connect-aborted", CleanupTimeout, CancellationToken.None);
            throw failure;
        }

        return Describe(device, plan, alreadyConnected: false, channelsIgnored: false, elapsed);
    }

    // Applies the ownership rules; returns the MCP entry for an idempotent repeat, or null when a fresh connect may start.
    private async Task<ConnectionEntry?> CheckOwnershipAsync(Device device, CancellationToken token)
    {
        if (device.DeviceState != DeviceState.Disconnected)
        {
            var owned = Session.GetOwned(device);
            if (owned is not null && device.DeviceState == DeviceState.Connected)
            {
                return owned;
            }

            throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is {device.DeviceState} and not an MCP connection (the app or another connect uses it).");
        }

        var inUse = await Session.DevicesInUseAsync(token);
        return inUse.Contains(device.Id)
            ? throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is open on a page or used by a creation in the app.")
            : null;
    }

    // Runs ConnectAsync on the UI thread; returns null on success, otherwise the error (the device is cleaned up).
    private async Task<McpToolException?> ConnectAsync(Device device, ChannelPlan plan, bool requestInfo, int timeoutMs, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        var outcome = DeviceConnectionResult.Error;
        McpToolException? failure = null;
        string? reason = null;
        try
        {
            await Session.Dispatcher.InvokeAsync(
                async () =>
                {
                    // The marker is set inside the UI lambda: dispatchers do not flow the execution context. The watch of the
                    // platform starts there too, so what it sees belongs to this attempt and to no other.
                    using var scope = ConnectionOrigin.BeginMcp(device);
                    using var watch = _explainer?.Watch();
                    outcome = await device.ConnectAsync(false, Session.OnDeviceLost, plan.ToConfigurations(), true, requestInfo, linked.Token);
                    reason = outcome == DeviceConnectionResult.Ok ? null : watch?.Explain();
                },
                DispatchTimeout,
                linked.Token);
        }
        catch (UiDispatchTimeoutException)
        {
            failure = ControlErrors.Make(ControlErrors.UiUnavailable, "The UI thread did not start the connect; nothing was connected.");
        }
        catch (OperationCanceledException)
        {
            outcome = DeviceConnectionResult.Canceled;
        }
        catch (Exception ex)
        {
            // Any other exception of the device: clean up like for a failed connect (half connected links must not stay).
            _audit.Warning($"connect dev={device.Id} threw {ex.GetType().Name}: {ex.Message}");
            failure = ControlErrors.Make(ControlErrors.ConnectFailed, $"The device threw while connecting: {ex.Message} (deviceState {device.DeviceState}).");
        }

        if (failure is null && outcome == DeviceConnectionResult.Ok && device.DeviceState == DeviceState.Connected)
        {
            return null;
        }

        failure ??= outcome == DeviceConnectionResult.Canceled
            ? timeout.IsCancellationRequested
                ? ControlErrors.Make(ControlErrors.ConnectTimeout, $"No connection within {timeoutMs} ms; the device was disconnected again.")
                : ControlErrors.Make(ControlErrors.Cancelled, "The request was cancelled; the device was disconnected again.")
            : ControlErrors.Make(ControlErrors.ConnectFailed, $"The device could not be connected (deviceState {device.DeviceState}).{(reason is null ? string.Empty : " " + reason)}");
        await CleanUpAsync(device);
        return failure;
    }

    // After a failed connect: make sure the device is disconnected and the half registered entry is gone.
    private async Task CleanUpAsync(Device device)
    {
        try
        {
            if (device.DeviceState != DeviceState.Disconnected)
            {
                await Session.Dispatcher.InvokeAsync(device.DisconnectAsync, DispatchTimeout, CancellationToken.None).WaitAsync(CleanupTimeout, _time);
            }
        }
        catch (Exception ex)
        {
            _audit.Warning($"cleanup after failed connect dev={device.Id}: {ex.Message}");
        }

        if (_registry.Get(device.Id) is { Owner: ConnectionOwner.Mcp, Device: null } stale)
        {
            _registry.Remove(stale);
        }
    }

    // Validates the channels argument against the device.
    private static ChannelPlan ParsePlan(ControlArgs args, Device device)
    {
        var items = args.GetObjectArray("channels", 16, ChannelProperties);
        if (items is null)
        {
            return ChannelPlan.Empty;
        }

        var setups = new List<ChannelSetup>();
        foreach (var item in items)
        {
            if (!item.Has("channel"))
            {
                throw new McpArgumentException("Every channel item needs 'channel'.");
            }

            var channel = item.GetInt("channel", 0, 0, 15);

            if (channel >= device.NumberOfChannels)
            {
                throw new McpArgumentException($"Channel {channel} does not exist (the device has {device.NumberOfChannels} channels).");
            }

            if (setups.Any(s => s.Channel == channel))
            {
                throw new McpArgumentException($"Channel {channel} is configured twice.");
            }

            setups.Add(ParseSetup(item, channel, device));
        }

        return new ChannelPlan(setups);
    }

    private static ChannelSetup ParseSetup(ControlArgs item, int channel, Device device)
    {
        var type = item.GetString("type") ?? "motor";
        if (type is not ("motor" or "servo"))
        {
            throw new McpArgumentException("Channel type must be 'motor' or 'servo'.");
        }

        if (type == "motor")
        {
            return item.Has("maxServoAngle") || item.Has("servoBaseAngle")
                ? throw new McpArgumentException($"Channel {channel} is a motor: maxServoAngle and servoBaseAngle are only for servo channels.")
                : new ChannelSetup(channel, ChannelKind.Motor, ChannelPlan.DefaultMaxServoAngle, 0);
        }

        if (!device.IsOutputTypeSupported(channel, ChannelOutputType.ServoMotor))
        {
            throw new McpArgumentException($"Channel {channel} of this device does not support servo mode.");
        }

        return new ChannelSetup(channel, ChannelKind.Servo, ParseMaxServoAngle(item, channel, device), item.GetInt("servoBaseAngle", 0, -180, 180));
    }

    // The schema cannot know the device, so the upper bound is checked here against the limit the device reports for the
    // channel (180 unless the device supports a larger range, like the MKH4.0). The base angle keeps its fixed +/-180 range.
    private static int ParseMaxServoAngle(ControlArgs item, int channel, Device device)
    {
        var angle = item.GetInt("maxServoAngle", ChannelPlan.DefaultMaxServoAngle, 1, int.MaxValue);
        var limit = device.GetMaxServoAngleLimit(channel);
        return angle > limit
            ? throw new McpArgumentException($"maxServoAngle {angle} is above the limit of {limit} degrees of channel {channel} of this device.")
            : angle;
    }

    private static bool SamePlan(ChannelPlan a, ChannelPlan b)
        => a.Channels.Count == b.Channels.Count && a.Channels.OrderBy(c => c.Channel).SequenceEqual(b.Channels.OrderBy(c => c.Channel));

    private JsonObject Describe(Device device, ChannelPlan plan, bool alreadyConnected, bool channelsIgnored, TimeSpan elapsed)
    {
        var json = new JsonObject
        {
            ["deviceId"] = device.Id,
            ["name"] = device.Name,
            ["deviceType"] = device.DeviceType.ToString(),
            ["deviceState"] = device.DeviceState.ToString(),
            ["owner"] = "mcp",
            ["alreadyConnected"] = alreadyConnected,
            ["firmware"] = device.FirmwareVersion,
            ["hardware"] = device.HardwareVersion,
            ["elapsedMs"] = (long)elapsed.TotalMilliseconds,
            ["channels"] = DescribePlan(plan),
            ["numberOfChannels"] = device.NumberOfChannels,
            ["rawSupported"] = _registry.Get(device.Id)?.Wrapper?.CanWriteRaw == true,
        };
        if (channelsIgnored)
        {
            json["channelsIgnored"] = true;
        }

        return json;
    }
}
