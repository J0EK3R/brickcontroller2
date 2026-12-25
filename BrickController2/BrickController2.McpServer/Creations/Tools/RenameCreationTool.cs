// Tool rename_creation.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Renames a creation. The app does not check for duplicates, this tool does (case-insensitive).
/// </summary>
public sealed class RenameCreationTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public RenameCreationTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "rename_creation";

    /// <inheritdoc />
    public override string Description =>
        "Renames a creation (needs 'allow control'). creation = id or name, newName is trimmed, 1..100 characters, no control characters. A name that another creation has (case-insensitive) is refused with name_taken; "
        + "changing only the case of the own name is allowed. Refused with item_in_use while the creation is open in an editor or the player, store_failed when the database failed (the old name stays). Answer: id, oldName, name, changed.";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["creation", "newName"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["creation", "newName"],
        ("creation", IdOrName("Creation id or name.")),
        ("newName", ControlSchema.Text("The new name.", BundleLimits.MaxNameChars)));

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"creation={args.GetIdOrName("creation")}";

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var newName = NameResolver.Clean(args.GetRequiredString("newName"), "newName");
        return Gateway.RunAsync(
            async scope =>
            {
                var creation = FindCreation(scope, args);
                scope.RequireCreationFree(creation);
                var oldName = creation.Name;
                if (oldName == newName)
                {
                    return Describe(creation.Id, oldName, newName, changed: false);
                }

                if (scope.Manager.Creations.Any(c => c != creation && NameResolver.Same(c.Name, newName)))
                {
                    throw ControlErrors.Make(ControlErrors.NameTaken, $"Another creation is already named '{newName}'.");
                }

                try
                {
                    await ImportEngine.RenameAsync(scope.Manager, creation, newName);
                }
                catch (System.Exception ex)
                {
                    throw ControlErrors.Make(ControlErrors.StoreFailed, $"The rename failed ({ex.Message}); the name is unchanged.");
                }

                return Describe(creation.Id, oldName, newName, changed: true);
            },
            needOpenItems: true,
            token);
    }

    private static JsonObject Describe(int id, string oldName, string name, bool changed)
        => new() { ["id"] = id, ["oldName"] = oldName, ["name"] = name, ["changed"] = changed };
}
