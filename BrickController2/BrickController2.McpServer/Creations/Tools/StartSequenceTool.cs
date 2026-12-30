// Tool start_sequence: a bounded test run of a stored sequence on one channel of an MCP-owned device.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Sequences;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Plays a sequence on one output as a test. It has the safety of <c>set_output</c>: control switched on, a device that is
/// connected and owned by MCP, a lease that expires by itself (250 ms, renewed every 50 ms), a hard time limit (also for
/// looping sequences) and a zero at the end. See <see cref="SequenceRunner"/> for what ends a run.
/// </summary>
public sealed class StartSequenceTool : ControlToolBase
{
    private static readonly string[] Properties = ["sequence", "deviceId", "channel", "invert", "maxMs"];

    private readonly CreationGateway _gateway;
    private readonly OutputLeaseManager _leases;
    private readonly CalibrationGuard _guard;
    private readonly ControlAudit _audit;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public StartSequenceTool(ControlGate gate, IDeviceManager devices, ControlSession session, CreationGateway gateway, OutputLeaseManager leases, CalibrationGuard guard, ControlAudit audit)
        : base(gate, devices, session)
    {
        _gateway = gateway;
        _leases = leases;
        _guard = guard;
        _audit = audit;
    }

    /// <inheritdoc />
    public override string Name => "start_sequence";

    /// <inheritdoc />
    public override string Description =>
        "Test-plays a stored sequence on one channel of a device connected with connect_device (needs 'allow control'). sequence = id or name, deviceId, channel, invert (default false), maxMs (100..60000, default = the total duration of the sequence, "
        + "looping sequences 10000; the run always ends at maxMs). It runs on 250 ms output leases renewed every 50 ms, like set_output: the channel returns to 0 (a servo to its centre) when the sequence or maxMs is over, on stop_sequence, "
        + "stop_all, disconnect_device, a page taking the device over, 'allow control' switched off, a lost link, or when set_output touches the channel; if the server dies the lease runs out within 250 ms. "
        + "On a servo channel (connect_device type servo) the value -1..1 is the position. Refused with channel_busy (a lease or run exists on the channel: set_output 0 / stop_sequence first), too_many_runs (8), not_connected, not_owned, device_busy (calibrating), "
        + "rate_limited, set_failed. Answer: run {id, sequence, deviceId, channel, invert, kind, startedAt, endsAt, maxMs} and runs[] (all active runs). The sequence cannot be changed or deleted while it runs (sequence_running).";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["sequence", "deviceId", "channel"],
        ("sequence", IdOrNameSchema()),
        ("deviceId", ControlSchema.Text("Device id from list_devices.")),
        ("channel", ControlSchema.Integer("Channel number.", 0, 15)),
        ("invert", ControlSchema.Boolean("Negate the values.", false)),
        ("maxMs", ControlSchema.Integer("Hard time limit.", SequenceRunner.MinRunMs, SequenceRunner.MaxRunMs)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        // Read before anything is checked: a stop that begins or ends after this point refuses the start.
        var generation = _leases.StopGeneration;
        var args = ControlArgs.From(arguments, Properties);
        var key = args.GetIdOrName("sequence") ?? throw new McpArgumentException("Argument 'sequence' is required.");
        var device = FindDevice(args.GetRequiredString("deviceId"));
        var channel = args.GetInt("channel", -1, 0, 15);
        if (!args.Has("channel"))
        {
            throw new McpArgumentException("Argument 'channel' is required.");
        }

        if (channel >= device.NumberOfChannels)
        {
            throw new McpArgumentException($"Channel {channel} does not exist (the device has {device.NumberOfChannels} channels).");
        }

        var invert = args.GetBool("invert", false);
        var maxMsArgument = args.Has("maxMs") ? args.GetInt("maxMs", 0, SequenceRunner.MinRunMs, SequenceRunner.MaxRunMs) : (int?)null;
        var entry = RequireOwnedConnection(device);
        if (_guard.IsCalibrating(device.Id))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being calibrated; try again in a moment.");
        }

        // The stored sequence is read on the UI thread (bound collection); the run itself never needs it.
        var snapshot = await _gateway.RunAsync(scope => Task.FromResult(Copy(NavigateArgs.ResolveSequence(scope.Manager.Sequences.ToList(), key))), needOpenItems: false, cancellationToken);
        var total = SequenceSampler.TotalMs(snapshot.ControlPoints.Select(p => (p.Value, p.DurationMs)).ToList());
        if (snapshot.ControlPoints.Count == 0 || total <= 0)
        {
            throw new McpArgumentException($"Sequence '{snapshot.Name}' has no points or no duration, there is nothing to play.");
        }

        var maxMs = maxMsArgument ?? Math.Clamp(snapshot.Loop ? SequenceRunner.DefaultLoopMs : total, SequenceRunner.MinRunMs, SequenceRunner.MaxRunMs);
        if (!_leases.TryAcquireSetRate(device.Id, out var retryAfterMs))
        {
            throw ControlErrors.Make(ControlErrors.RateLimited, $"At most 20 set_output / start_sequence calls per second and device; retryAfterMs={retryAfterMs}.");
        }

        try
        {
            var run = _gateway.Runner.Start(snapshot, device, channel, entry.Plan.IsServo(channel), invert, maxMs, generation);
            return new JsonObject { ["run"] = run.ToJson(), ["runs"] = SequenceRuns.Active(_gateway.Runner) };
        }
        catch (McpToolException ex)
        {
            _audit.Warning($"start_sequence seq={key} dev={device.Id} ch={channel} refused: {ex.Message}");
            throw;
        }
    }

    // A private copy: the run must not see later edits of the stored sequence (and holds no live model object).
    private static Sequence Copy(Sequence sequence) => new()
    {
        Id = sequence.Id,
        Name = sequence.Name,
        Loop = sequence.Loop,
        Interpolate = sequence.Interpolate,
        ControlPoints = new(sequence.ControlPoints.Select(p => new SequenceControlPoint { Value = p.Value, DurationMs = p.DurationMs })),
    };

    private static JsonObject IdOrNameSchema() => new() { ["type"] = new JsonArray("string", "integer"), ["description"] = "Sequence id or name." };
}

/// <summary>
/// Helpers for the answers that list runs.
/// </summary>
public static class SequenceRuns
{
    /// <summary>
    /// The active runs as JSON.
    /// </summary>
    /// <param name="runner">The runner.</param>
    public static JsonArray Active(SequenceRunner runner) => new(runner.ActiveRuns().Select(r => (JsonNode)r.ToJson()).ToArray());
}
