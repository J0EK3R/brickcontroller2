// Tool import_creations: restores or adds creations (and their sequences) from a bundle.
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Imports a bundle (or the app's own creation JSON or share wrapper). All input is validated before the first write.
/// </summary>
public sealed class ImportCreationsTool : CreationToolBase
{
    private readonly ImportEngine _engine;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ImportCreationsTool(ControlGate gate, CreationGateway gateway, ImportEngine engine) : base(gate, gateway)
    {
        _engine = engine;
    }

    /// <inheritdoc />
    public override string Name => "import_creations";

    /// <inheritdoc />
    public override string Description =>
        "Imports creations and the sequences that come with them (needs 'allow control'). Input: bundle (object) or json (text) - a bc2-bundle from export_creations, an app creation JSON or an app share wrapper (not the compact gzip string). "
        + "Everything is validated before the first write; dryRun=true only returns the plan (plan[] with the final names). onConflict (creations) and sequenceConflict (sequences): rename (default, 'name 1'), replace, skip. "
        + "Items with identical content are never rewritten ('identical'/'reused'), so a restore can be repeated. A sequence with the same name but other content is imported under a new name and the actions are rewritten. "
        + "deviceMap {oldId:newId} rewrites device ids; only[] imports just these creations of the bundle. replace never leaves zero copies (new copy first, then old one is deleted) but gives the creation a NEW id. "
        + "Refused with item_in_use while a creation to be replaced is open in an editor or the player. Failures: invalid_bundle, unsupported_version, unsupported_format, bundle_too_large, limit_exceeded, invalid_name, store_failed, partial_write (lists what was written). "
        + "Answer: dryRun, source, written[] / plan[] ({kind, name, finalName, action, id}), warnings[] (unknown devices, sequences, macros are only warnings).";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["bundle", "json", "dryRun", "onConflict", "sequenceConflict", "deviceMap", "only"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema()
    {
        var schema = ControlSchema.Object(
            [],
            [
                .. InputSchema(),
                ("dryRun", ControlSchema.Boolean("Only plan, write nothing.", false)),
                ("onConflict", ControlSchema.Text("rename (default), replace or skip when a creation name exists.")),
                ("sequenceConflict", ControlSchema.Text("rename (default), replace or skip when a sequence name exists with other content.")),
                ("deviceMap", new JsonObject { ["type"] = "object", ["description"] = "Old device id to new device id.", ["additionalProperties"] = new JsonObject { ["type"] = "string" } }),
                ("only", ControlSchema.Array("Names of the creations of the bundle to import (default all).", ControlSchema.Text("Creation name."), 1, BundleLimits.MaxCreations)),
            ]);
        return schema;
    }

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"dryRun={args.GetBool("dryRun", false)}";

    /// <inheritdoc />
    protected override async Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var options = new ImportOptions(
            args.GetBool("dryRun", false),
            Mode(args, "onConflict"),
            Mode(args, "sequenceConflict"),
            args.GetStringMap("deviceMap", 200),
            args.GetStringArray("only", BundleLimits.MaxCreations),
            CreationsPart: true);
        var read = ReadInput(args);
        var report = await Gateway.RunAsync(scope => _engine.RunAsync(scope, read, options), needOpenItems: true, token);
        return report.ToJson();
    }
}
