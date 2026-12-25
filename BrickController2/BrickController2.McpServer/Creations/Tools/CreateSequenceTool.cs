// Tool create_sequence.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Creates a sequence from a name and control points.
/// </summary>
public sealed class CreateSequenceTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public CreateSequenceTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "create_sequence";

    /// <inheritdoc />
    public override string Description =>
        "Creates a sequence (needs 'allow control'). name (1..100 characters, must not exist, case-insensitive), loop (default false), interpolate (default false), controlPoints[] (1..500 of {value -1..1, durationMs 1..60000}, total at most 600000 ms). "
        + "A sequence plays its points one after the other; with interpolate the value glides between the points, with loop it starts again. Refused with name_taken, invalid_name, limit_exceeded or store_failed. Answer: the new sequence (id, name, ..., controlPoints, usedBy). "
        + "Try it with start_sequence.";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["name", "loop", "interpolate", "controlPoints"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["name", "controlPoints"],
        ("name", ControlSchema.Text("Sequence name.", BundleLimits.MaxNameChars)),
        ("loop", ControlSchema.Boolean("Start again after the last point.", false)),
        ("interpolate", ControlSchema.Boolean("Glide between the points.", false)),
        ("controlPoints", SequenceArgs.Schema("The points in order.")));

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"name={args.GetString("name")}";

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var dto = new BundleSequence { Name = NameResolver.Clean(args.GetRequiredString("name"), "name"), Loop = args.GetBool("loop", false), Interpolate = args.GetBool("interpolate", false) };
        dto.Points.AddRange(SequenceArgs.ReadPoints(args, required: true)!);
        return Gateway.RunAsync(
            async scope =>
            {
                if (scope.Manager.Sequences.Any(s => NameResolver.Same(s.Name, dto.Name)))
                {
                    throw ControlErrors.Make(ControlErrors.NameTaken, $"A sequence named '{dto.Name}' already exists.");
                }

                try
                {
                    var created = await ImportEngine.InsertSequenceAsync(scope.Manager, dto, dto.Name);
                    return SequenceJson.Describe(created, scope.Manager.Creations.ToList(), withPoints: true);
                }
                catch (System.Exception ex)
                {
                    throw ControlErrors.Make(ControlErrors.StoreFailed, $"The sequence could not be stored ({ex.Message}); nothing was written.");
                }
            },
            needOpenItems: true,
            token);
    }
}
