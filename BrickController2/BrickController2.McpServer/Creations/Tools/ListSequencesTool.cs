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
        "Lists the stored sequences (read-only, no 'allow control' needed): id, name, loop, interpolate, points, totalDurationMs and usedBy[] (creation, profile). "
        + "get_sequence adds the control points.";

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
            var items = scope.Manager.Sequences.Select(s => (JsonNode)SequenceJson.Describe(s, creations, withPoints: false)).ToArray();
            return Task.FromResult(new JsonObject { ["sequences"] = new JsonArray(items) });
        },
        needOpenItems: false,
        token);
}
