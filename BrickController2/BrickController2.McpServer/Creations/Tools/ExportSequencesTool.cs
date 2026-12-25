// Tool export_sequences.
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Backs up sequences in the same bundle format as the creations.
/// </summary>
public sealed class ExportSequencesTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ExportSequencesTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "export_sequences";

    /// <inheritdoc />
    public override string Description =>
        "Exports sequences as a bc2-bundle (read-only, no 'allow control' needed), the same format as export_creations; import_sequences takes it back. sequences[] (ids as text or names) picks some, without it all sequences are exported. Answer: bundle, counts, sizeBytes.";

    /// <inheritdoc />
    public override bool IsReadOnly => true;

    /// <inheritdoc />
    protected override string[] Properties => ["sequences"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("sequences", ControlSchema.Array("Sequence ids (as text) or names; omitted = all.", ControlSchema.Text("Id or name."), 1, BundleLimits.MaxSequences)));

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var keys = args.GetStringArray("sequences", BundleLimits.MaxSequences);
        return Gateway.RunAsync(
            scope =>
            {
                var all = scope.Manager.Sequences.ToList();
                var picked = keys is null ? all : keys.Select(k => NavigateArgs.ResolveSequence(all, k)).Distinct().ToList();
                var bundle = BundleWriter.ToJson(BundleBuilder.ForSequences(picked), Gateway.Now);
                return Task.FromResult(new JsonObject
                {
                    ["bundle"] = bundle,
                    ["counts"] = new JsonObject { ["sequences"] = picked.Count },
                    ["sizeBytes"] = bundle.ToJsonString().Length,
                });
            },
            needOpenItems: false,
            token);
    }
}
