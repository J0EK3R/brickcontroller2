// Tool validate_creation: finds missing devices, sequences, macros and channels.
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Validates a stored creation or the creations of a bundle against this installation. Changes nothing.
/// </summary>
public sealed class ValidateCreationTool : CreationToolBase
{
    private readonly CreationValidator _validator;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ValidateCreationTool(ControlGate gate, CreationGateway gateway, CreationValidator validator) : base(gate, gateway)
    {
        _validator = validator;
    }

    /// <inheritdoc />
    public override string Name => "validate_creation";

    /// <inheritdoc />
    public override string Description =>
        "Checks a stored creation (creation = id or name) or the creations of a bundle (bundle / json, optional deviceMap) without changing anything (read-only, no 'allow control' needed). "
        + "problems[] have severity (error / warning), code (unknown_device, channel_out_of_range, output_type_unsupported, unknown_sequence, unknown_macro, no_profiles), profile, event, device, channel and text. "
        + "ok is true when there is no error. Use it before playing a creation or to prepare a deviceMap for import_creations.";

    /// <inheritdoc />
    public override bool IsReadOnly => true;

    /// <inheritdoc />
    protected override string[] Properties => ["creation", "bundle", "json", "deviceMap"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        [],
        [
            ("creation", IdOrName("Creation id or name (alternative to bundle / json).")),
            .. InputSchema(),
            ("deviceMap", new JsonObject { ["type"] = "object", ["description"] = "Old device id to new device id (with bundle / json).", ["additionalProperties"] = new JsonObject { ["type"] = "string" } }),
        ]);

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var stored = args.GetIdOrName("creation");
        var hasInput = args.Has("bundle") || args.Has("json");
        if ((stored is null) == !hasInput)
        {
            throw new BrickController2.McpServer.Protocol.McpArgumentException("Give either 'creation' or 'bundle' / 'json', exactly one of them.");
        }

        var read = hasInput ? ReadInput(args) : null;
        var map = args.GetStringMap("deviceMap", 200);
        return Gateway.RunAsync(
            scope =>
            {
                var names = new HashSet<string>(CreationQueries.SequenceNames(scope.Manager.Sequences));
                List<BundleCreation> creations;
                if (read is null)
                {
                    creations = [ModelMapper.FromModel(FindCreation(scope, args))];
                }
                else
                {
                    ImportEngine.ApplyDeviceMap(read.Bundle, map);
                    names.UnionWith(read.Bundle.Sequences.Select(s => s.Name));
                    creations = read.Bundle.Creations;
                }

                var problems = creations.SelectMany(c => _validator.Validate(c, names)).ToList();
                return Task.FromResult(new JsonObject
                {
                    ["ok"] = problems.All(p => p.Severity != "error"),
                    ["checked"] = creations.Count,
                    ["problems"] = new JsonArray(problems.Select(p => (JsonNode)p.ToJson()).ToArray()),
                });
            },
            needOpenItems: false,
            token);
    }
}
