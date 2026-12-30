// Tool stop_sequence: ends test runs at once.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Sequences;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Stops one run, the runs of a device (or one of its channels) or all runs, and writes 0 to the channels.
/// </summary>
public sealed class StopSequenceTool : ControlToolBase
{
    private static readonly string[] Properties = ["runId", "deviceId", "channel"];

    private readonly SequenceRunner _runner;
    private readonly ControlAudit _audit;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public StopSequenceTool(ControlGate gate, IDeviceManager devices, ControlSession session, SequenceRunner runner, ControlAudit audit)
        : base(gate, devices, session)
    {
        _runner = runner;
        _audit = audit;
    }

    /// <inheritdoc />
    public override string Name => "stop_sequence";

    /// <inheritdoc />
    public override string Description =>
        "Stops sequence test runs at once (needs 'allow control'): runId (from start_sequence / list_sequences) stops one run, deviceId (+ optional channel) the runs of that device or channel, without arguments all runs. "
        + "The channels get value 0 (a servo returns to its centre). Nothing running is not an error. stop_all also ends every run. Answer: stopped[] (run with endReason) and runs[] (the runs that are still active).";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("runId", ControlSchema.Integer("Run id.", 1, int.MaxValue)),
        ("deviceId", ControlSchema.Text("Device id from list_devices.")),
        ("channel", ControlSchema.Integer("Channel number (with deviceId).", 0, 15)));

    /// <inheritdoc />
    public override Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var args = ControlArgs.From(arguments, Properties);
        var hasRun = args.Has("runId");
        if (hasRun && (args.Has("deviceId") || args.Has("channel")))
        {
            throw new McpArgumentException("Give either runId or deviceId (+ channel), not both.");
        }

        if (args.Has("channel") && !args.Has("deviceId"))
        {
            throw new McpArgumentException("Argument 'channel' needs 'deviceId'.");
        }

        System.Func<SequenceRun, bool> selector = _ => true;
        if (hasRun)
        {
            var id = args.GetInt("runId", 0, 1, int.MaxValue);
            var known = _runner.ActiveRuns().Concat(_runner.FinishedRuns()).Any(r => r.Id == id);
            selector = known ? r => r.Id == id : throw ControlErrors.Make(ControlErrors.UnknownRun, $"No sequence run with id {id}.");
        }
        else if (args.Has("deviceId"))
        {
            var deviceId = FindDevice(args.GetRequiredString("deviceId")).Id;
            int? channel = args.Has("channel") ? args.GetInt("channel", 0, 0, 15) : null;
            selector = r => r.Device.Id == deviceId && (channel is null || r.Channel == channel);
        }

        var stopped = _runner.Stop(selector);
        _audit.Info($"stop_sequence stopped={stopped.Count}");
        return Task.FromResult(new JsonObject
        {
            ["stopped"] = new JsonArray(stopped.Select(r => (JsonNode)new JsonObject { ["run"] = r.ToJson(), ["reason"] = r.EndReason }).ToArray()),
            ["runs"] = SequenceRuns.Active(_runner),
        });
    }
}
