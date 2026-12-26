// Tool set_output: drives channels for a limited time.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Sets channel values as leases: the value runs for <c>ttlMs</c> (100..10000) and the channel then returns to 0 by itself
/// (a servo returns to its centre). A new call replaces the lease of the channel, value 0 stops it at once. Runs on the
/// calling thread, never on the UI thread.
/// </summary>
public sealed class SetOutputTool : ControlToolBase
{
    private static readonly string[] Properties = ["deviceId", "channel", "value", "outputs", "ttlMs"];
    private static readonly string[] OutputProperties = ["channel", "value"];
    private readonly OutputLeaseManager _leases;
    private readonly TimeProvider _time;
    private readonly CalibrationGuard _guard;
    private readonly TransmitterCheck _transmitter;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public SetOutputTool(ControlGate gate, IDeviceManager devices, ControlSession session, OutputLeaseManager leases, TimeProvider time, CalibrationGuard guard, TransmitterCheck transmitter)
        : base(gate, devices, session)
    {
        _leases = leases;
        _time = time;
        _guard = guard;
        _transmitter = transmitter;
    }

    /// <inheritdoc />
    public override string Name => "set_output";

    /// <inheritdoc />
    public override string Description =>
        "Drives output channels of a device connected with connect_device (needs 'allow control'). Every value is a lease: it runs for ttlMs (100..10000, default 1000) "
        + "and the channel then returns to 0 by itself; servo channels return to their centre. Repeat the call to keep driving, use ttlMs <= 2000 so the motor stops quickly "
        + "when you stop calling. value 0 stops the channel at once. Either channel+value or outputs (up to 8 channels). Not an emergency stop: use stop_all for that. "
        + "The answer carries 'warnings' when Bluetooth is off or not available (telegrams are then recorded but may not leave the device); no warning does not prove that a telegram was sent.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["deviceId"],
        ("deviceId", ControlSchema.Text("Device id from list_devices.")),
        ("channel", ControlSchema.Integer("Channel number (with value).", 0, 15)),
        ("value", ControlSchema.Number("-1..1. 0 stops the channel at once (servo: centre).", -1, 1)),
        ("outputs", ControlSchema.Array(
            "Several channels in one call (alternative to channel/value).",
            ControlSchema.Object(
                ["channel", "value"],
                ("channel", ControlSchema.Integer("Channel number.", 0, 15)),
                ("value", ControlSchema.Number("-1..1.", -1, 1))),
            1,
            8)),
        ("ttlMs", ControlSchema.Integer("Run time. Repeat the call to keep driving; the channel returns to 0 by itself.", OutputLeaseManager.MinTtlMs, OutputLeaseManager.MaxTtlMs, OutputLeaseManager.DefaultTtlMs)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        // Read before anything is checked: a stop that begins or ends after this point refuses the request (see StopGeneration).
        var generation = _leases.StopGeneration;
        var args = ControlArgs.From(arguments, Properties);
        var device = FindDevice(args.GetRequiredString("deviceId"));
        var ttlMs = args.GetInt("ttlMs", OutputLeaseManager.DefaultTtlMs, OutputLeaseManager.MinTtlMs, OutputLeaseManager.MaxTtlMs);
        var outputs = ParseOutputs(args, device);
        var entry = RequireOwnedConnection(device);
        if (_guard.IsCalibrating(device.Id))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being calibrated; try again in a moment.");
        }

        if (!_leases.TryAcquireSetRate(device.Id, out var retryAfterMs))
        {
            throw ControlErrors.Make(ControlErrors.RateLimited, $"At most 20 set_output calls per second and device; retryAfterMs={retryAfterMs}.");
        }

        var applied = new JsonArray();
        foreach (var (channel, value) in outputs)
        {
            var servo = entry.Plan.IsServo(channel);
            LeaseInfo? lease;
            try
            {
                lease = _leases.Apply(device, channel, value, servo, ttlMs, generation);
            }
            catch (OutputRefusedException refused)
            {
                // A stop (control off, server stop, release) won the race against this call: nothing was written.
                throw ControlErrors.Make(refused.Refusal.Code, refused.Refusal.Text);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var done = string.Join(",", applied.Select(a => a!["channel"]));
                throw ControlErrors.Make(ControlErrors.SetFailed, $"Channel {channel} failed: {ex.Message}. Already applied channels: [{done}].");
            }

            applied.Add(Describe(channel, value, servo, ttlMs, lease));
        }

        var result = new JsonObject { ["deviceId"] = device.Id, ["applied"] = applied, ["serverTime"] = ToolJson.Timestamp(_time.GetUtcNow()) };

        // After the leases are applied: a slow or failing check can never hold back or fail a drive.
        if (await _transmitter.GetWarningAsync() is { } warning)
        {
            result["warnings"] = new JsonArray(warning);
        }

        return result;
    }

    // Reads and validates channel/value or outputs.
    private static List<(int Channel, float Value)> ParseOutputs(ControlArgs args, Device device)
    {
        var items = args.GetObjectArray("outputs", 8, OutputProperties);
        var single = args.Has("channel") || args.Has("value");
        if ((items is null) == !single)
        {
            throw new McpArgumentException("Give either channel+value or outputs, exactly one of them.");
        }

        var list = new List<(int, float)>();
        if (items is null)
        {
            list.Add((args.GetInt("channel", -1, 0, 15), args.GetRequiredNumber("value", -1, 1)));
            if (!args.Has("channel"))
            {
                throw new McpArgumentException("Argument 'channel' is required with 'value'.");
            }
        }
        else
        {
            if (items.Length == 0)
            {
                throw new McpArgumentException("Argument 'outputs' must not be empty.");
            }

            foreach (var item in items)
            {
                list.Add((item.GetInt("channel", -1, 0, 15), item.GetRequiredNumber("value", -1, 1)));
                if (!item.Has("channel"))
                {
                    throw new McpArgumentException("Every output needs 'channel'.");
                }
            }
        }

        foreach (var (channel, _) in list)
        {
            if (channel >= device.NumberOfChannels)
            {
                throw new McpArgumentException($"Channel {channel} does not exist (the device has {device.NumberOfChannels} channels).");
            }
        }

        return list.Count != list.Select(o => o.Item1).Distinct().Count()
            ? throw new McpArgumentException("A channel appears twice.")
            : list;
    }

    private JsonObject Describe(int channel, float value, bool servo, int ttlMs, LeaseInfo? lease)
    {
        var json = new JsonObject { ["channel"] = channel, ["value"] = value, ["kind"] = servo ? "servo" : "motor", ["leased"] = lease is not null };
        if (lease is not null)
        {
            json["ttlMs"] = ttlMs;
            json["expiresAt"] = ToolJson.Timestamp(lease.Deadline);
            json["onExpiry"] = servo ? "centre" : "zero";
        }

        return json;
    }
}
