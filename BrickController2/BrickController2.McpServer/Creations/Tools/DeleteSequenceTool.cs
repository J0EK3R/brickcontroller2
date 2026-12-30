// Tool delete_sequence.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Deletes a sequence and returns its backup.
/// </summary>
public sealed class DeleteSequenceTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public DeleteSequenceTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "delete_sequence";

    /// <inheritdoc />
    public override string Description =>
        "Deletes a sequence (needs 'allow control'): sequence = id or name. A sequence that creations still play is refused with sequence_referenced (usedBy is listed) unless force=true; the creations then keep the dangling name "
        + "(there is no cascade, like in the app; validate_creation shows it). Also refused with item_in_use (open in the editor or played) and sequence_running. Answer: deleted {id, name}, usedBy[], backup (a bc2-bundle that import_sequences restores).";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["sequence", "force"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["sequence"],
        ("sequence", IdOrName("Sequence id or name.")),
        ("force", ControlSchema.Boolean("Delete although creations play it.", false)));

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"sequence={args.GetIdOrName("sequence")}";

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var force = args.GetBool("force", false);
        return Gateway.RunAsync(
            async scope =>
            {
                var sequence = FindSequence(scope, args);
                scope.RequireSequenceFree(sequence, renaming: false);
                var creations = scope.Manager.Creations.ToList();
                var usedBy = SequenceJson.UsedBy(sequence.Name, creations);
                if (usedBy.Count > 0 && !force)
                {
                    throw ControlErrors.Make(
                        ControlErrors.SequenceReferenced,
                        $"Sequence '{sequence.Name}' is played by {string.Join(", ", usedBy.Select(u => $"'{u!["creation"]}' ({u["profile"]})"))}; use force=true to delete it anyway.");
                }

                var backup = BundleWriter.ToJson(BundleBuilder.ForSequences([sequence]), Gateway.Now);
                var (id, name) = (sequence.Id, sequence.Name);
                try
                {
                    await scope.Manager.DeleteSequenceAsync(sequence);
                }
                catch (System.Exception ex)
                {
                    throw ControlErrors.Make(ControlErrors.StoreFailed, $"The delete failed ({ex.Message}); check list_sequences.");
                }

                return new JsonObject { ["deleted"] = new JsonObject { ["id"] = id, ["name"] = name }, ["usedBy"] = usedBy, ["backup"] = backup };
            },
            needOpenItems: true,
            token);
    }
}
