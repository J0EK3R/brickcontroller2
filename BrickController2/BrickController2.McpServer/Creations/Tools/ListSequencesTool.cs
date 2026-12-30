// Tool list_sequences.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Lists the stored sequences with the creations that play them.
/// </summary>
public sealed class ListSequencesTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ListSequencesTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "list_sequences";

    /// <inheritdoc />
    public override string Description =>
        "Lists the stored sequences (read-only, no 'allow control' needed): id, name, loop, interpolate, points, totalDurationMs, usedBy[] (creation, profile) and running (a start_sequence test run is active). "
        + "runs[] are the active test runs, lastRuns[] the finished ones (newest first, endReason says why they ended). get_sequence adds the control points.";

    /// <inheritdoc />
    public override bool IsReadOnly => true;

    /// <inheritdoc />
    protected override string[] Properties => [];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object([]);

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token) => Gateway.RunAsync(
        scope =>
        {
            var creations = scope.Manager.Creations.ToList();
            var runner = Gateway.Runner;
            var items = scope.Manager.Sequences.Select(s =>
            {
                var json = SequenceJson.Describe(s, creations, withPoints: false);
                json["running"] = runner.IsRunningFor(s);
                return (JsonNode)json;
            }).ToArray();
            return Task.FromResult(new JsonObject
            {
                ["sequences"] = new JsonArray(items),
                ["runs"] = new JsonArray(runner.ActiveRuns().Select(r => (JsonNode)r.ToJson()).ToArray()),
                ["lastRuns"] = new JsonArray(runner.FinishedRuns().Select(r => (JsonNode)r.ToJson()).ToArray()),
            });
        },
        needOpenItems: false,
        token);
}
