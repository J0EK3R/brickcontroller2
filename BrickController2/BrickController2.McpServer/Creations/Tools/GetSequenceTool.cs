// Tool get_sequence.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// One sequence including its control points.
/// </summary>
public sealed class GetSequenceTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public GetSequenceTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "get_sequence";

    /// <inheritdoc />
    public override string Description =>
        "Returns one sequence (read-only, no 'allow control' needed): sequence = id or name. Answer: id, name, loop, interpolate, points, totalDurationMs, controlPoints[] (value -1..1, durationMs) and usedBy[].";

    /// <inheritdoc />
    public override bool IsReadOnly => true;

    /// <inheritdoc />
    protected override string[] Properties => ["sequence"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(["sequence"], ("sequence", IdOrName("Sequence id or name.")));

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token) => Gateway.RunAsync(
        scope => Task.FromResult(SequenceJson.Describe(FindSequence(scope, args), scope.Manager.Creations.ToList(), withPoints: true)),
        needOpenItems: false,
        token);
}
