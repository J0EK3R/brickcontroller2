// Tool export_creations: a versioned JSON bundle of creations including the sequences they play.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Backs up creations. The bundle holds neither device data nor ids; device ids are plain references.
/// </summary>
public sealed class ExportCreationsTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ExportCreationsTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "export_creations";

    /// <inheritdoc />
    public override string Description =>
        "Exports creations as a versioned JSON bundle (read-only, no 'allow control' needed): 'bundle' is an object {format:\"bc2-bundle\", version:1, creations[], sequences[]} that import_creations takes back. "
        + "creations[] (ids as text or names) picks some, without it all creations are exported. includeSequences (default true) adds the sequences they play; missingSequences[] lists referenced sequences that do not exist. "
        + "The bundle holds no device data, only device ids (map them on import with deviceMap). Answer: bundle, counts, missingSequences, sizeBytes.";

    /// <inheritdoc />
    public override bool IsReadOnly => true;

    /// <inheritdoc />
    protected override string[] Properties => ["creations", "includeSequences"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        ("creations", ControlSchema.Array("Creation ids (as text) or names; omitted = all.", ControlSchema.Text("Id or name."), 1, BundleLimits.MaxCreations)),
        ("includeSequences", ControlSchema.Boolean("Add the sequences the creations play.", true)));

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var keys = args.GetStringArray("creations", BundleLimits.MaxCreations);
        var include = args.GetBool("includeSequences", true);
        return Gateway.RunAsync(
            scope =>
            {
                var all = scope.Manager.Creations.ToList();
                var picked = keys is null ? all : keys.Select(k => NavigateArgs.ResolveCreation(all, k)).Distinct().ToList();
                var built = BundleBuilder.ForCreations(picked, scope.Manager.Sequences, include);
                var bundle = BundleWriter.ToJson(built.Bundle, Gateway.Now);
                return Task.FromResult(new JsonObject
                {
                    ["bundle"] = bundle,
                    ["counts"] = new JsonObject { ["creations"] = built.Bundle.Creations.Count, ["sequences"] = built.Bundle.Sequences.Count },
                    ["missingSequences"] = Strings(built.MissingSequences),
                    ["sizeBytes"] = bundle.ToJsonString().Length,
                });
            },
            needOpenItems: false,
            token);
    }
}
