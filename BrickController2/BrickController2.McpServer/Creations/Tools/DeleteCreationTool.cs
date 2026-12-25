// Tool delete_creation: deletes a creation and returns a backup bundle.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Deletes a creation. The answer carries the last backup (a bundle that includes the sequences the creation plays); the
/// sequences themselves stay in the store.
/// </summary>
public sealed class DeleteCreationTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public DeleteCreationTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "delete_creation";

    /// <inheritdoc />
    public override string Description =>
        "Deletes a creation with all profiles, events and actions (needs 'allow control'). creation = id or name. The answer contains 'backup', a bc2-bundle with the creation and the sequences it plays "
        + "(import_creations restores it); the sequences themselves are NOT deleted. Refused with item_in_use while the creation is open in an editor or the player, store_failed when the database failed. Answer: deleted {id, name}, backup, sequencesKept.";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["creation"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(["creation"], ("creation", IdOrName("Creation id or name.")));

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"creation={args.GetIdOrName("creation")}";

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token) => Gateway.RunAsync(
        async scope =>
        {
            var creation = FindCreation(scope, args);
            scope.RequireCreationFree(creation);

            // The backup is taken first: the delete cannot be undone otherwise.
            var built = BundleBuilder.ForCreations([creation], scope.Manager.Sequences, includeSequences: true);
            var backup = BundleWriter.ToJson(built.Bundle, Gateway.Now);
            var (id, name) = (creation.Id, creation.Name);
            try
            {
                await scope.Manager.DeleteCreationAsync(creation);
            }
            catch (System.Exception ex)
            {
                throw ControlErrors.Make(ControlErrors.StoreFailed, $"The delete failed ({ex.Message}); check list_creations (the tree may be partly deleted). Backup taken before: {backup.ToJsonString()}");
            }

            return new JsonObject
            {
                ["deleted"] = new JsonObject { ["id"] = id, ["name"] = name },
                ["backup"] = backup,
                ["sequencesKept"] = built.Bundle.Sequences.Count,
                ["missingSequences"] = Strings(built.MissingSequences),
            };
        },
        needOpenItems: true,
        token);
}
