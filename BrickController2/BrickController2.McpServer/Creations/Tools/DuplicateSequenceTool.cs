// Tool duplicate_sequence.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Copies a sequence under a new name.
/// </summary>
public sealed class DuplicateSequenceTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public DuplicateSequenceTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "duplicate_sequence";

    /// <inheritdoc />
    public override string Description =>
        "Copies a sequence (needs 'allow control'): sequence = id or name; newName is optional, default '<name> copy' (made unique with a number when taken). A given newName that exists is refused with name_taken. "
        + "The copy has its own points (changing one never changes the other). Answer: the new sequence.";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["sequence", "newName"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["sequence"],
        ("sequence", IdOrName("Sequence id or name.")),
        ("newName", ControlSchema.Text("Name of the copy.", BundleLimits.MaxNameChars)));

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"sequence={args.GetIdOrName("sequence")}";

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var wanted = args.Has("newName") ? NameResolver.Clean(args.GetString("newName"), "newName") : null;
        return Gateway.RunAsync(
            async scope =>
            {
                var source = FindSequence(scope, args);
                bool Taken(string name) => scope.Manager.Sequences.Any(s => NameResolver.Same(s.Name, name));
                if (wanted is not null && Taken(wanted))
                {
                    throw ControlErrors.Make(ControlErrors.NameTaken, $"A sequence named '{wanted}' already exists.");
                }

                var name = wanted ?? NameResolver.Unique(NameResolver.Clean($"{source.Name} copy", "newName"), Taken, "sequence");
                try
                {
                    var copy = await ImportEngine.InsertSequenceAsync(scope.Manager, ModelMapper.FromModel(source), name);
                    return SequenceJson.Describe(copy, scope.Manager.Creations.ToList(), withPoints: true);
                }
                catch (System.Exception ex)
                {
                    throw ControlErrors.Make(ControlErrors.StoreFailed, $"The copy could not be stored ({ex.Message}); nothing was written.");
                }
            },
            needOpenItems: true,
            token);
    }
}
