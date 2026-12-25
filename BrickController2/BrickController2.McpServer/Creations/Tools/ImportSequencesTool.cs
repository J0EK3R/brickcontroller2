// Tool import_sequences.
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Imports sequences from a bundle with the same conflict rules as <c>import_creations</c>.
/// </summary>
public sealed class ImportSequencesTool : CreationToolBase
{
    private readonly ImportEngine _engine;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ImportSequencesTool(ControlGate gate, CreationGateway gateway, ImportEngine engine) : base(gate, gateway)
    {
        _engine = engine;
    }

    /// <inheritdoc />
    public override string Name => "import_sequences";

    /// <inheritdoc />
    public override string Description =>
        "Imports sequences (needs 'allow control'). Input: bundle (object) or json (text) - a bc2-bundle from export_sequences or an app sequence JSON. A bundle that holds creations is refused (invalid_bundle): use import_creations. "
        + "Same rules as import_creations: validated before the first write, dryRun, onConflict rename (default, 'name 1') / replace / skip, only[] (sequence names), identical content is never rewritten. "
        + "replace updates the stored sequence in place (id and name stay, creations keep working); it is refused with item_in_use while the sequence is open in the editor or a creation that plays it is in the player, and with sequence_running during a test run. "
        + "Answer: dryRun, source, written[] / plan[] ({kind, name, finalName, action, id}), warnings[].";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["bundle", "json", "dryRun", "onConflict", "only"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        [
            .. InputSchema(),
            ("dryRun", ControlSchema.Boolean("Only plan, write nothing.", false)),
            ("onConflict", ControlSchema.Text("rename (default), replace or skip when a sequence name exists with other content.")),
            ("only", ControlSchema.Array("Names of the sequences of the bundle to import (default all).", ControlSchema.Text("Sequence name."), 1, BundleLimits.MaxSequences)),
        ]);

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"dryRun={args.GetBool("dryRun", false)}";

    /// <inheritdoc />
    protected override async Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var mode = Mode(args, "onConflict");
        var options = new ImportOptions(args.GetBool("dryRun", false), mode, mode, new System.Collections.Generic.Dictionary<string, string>(), args.GetStringArray("only", BundleLimits.MaxSequences), CreationsPart: false);
        var read = ReadInput(args);
        var report = await Gateway.RunAsync(scope => _engine.RunAsync(scope, read, options), needOpenItems: true, token);
        return report.ToJson();
    }
}
