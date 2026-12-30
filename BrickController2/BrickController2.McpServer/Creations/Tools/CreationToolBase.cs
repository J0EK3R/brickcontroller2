// Shared base of the creation and sequence tools: gate, rate limit, audit, argument helpers.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Base of the 16 creation and sequence tools. Read tools (<see cref="IsReadOnly"/>) need no switch; every other tool first
/// requires "allow control" and takes a token of the shared rate limit. Every call of a changing tool writes one audit line
/// with the tool, the target and the outcome. Unknown arguments are argument errors.
/// </summary>
public abstract class CreationToolBase : IMcpTool
{
    private readonly ControlGate _gate;

    /// <summary>
    /// Creates the base.
    /// </summary>
    /// <param name="gate">Policy gate.</param>
    /// <param name="gateway">UI thread access to the store.</param>
    protected CreationToolBase(ControlGate gate, CreationGateway gateway)
    {
        _gate = gate;
        Gateway = gateway;
    }

    /// <inheritdoc />
    public abstract string Name { get; }

    /// <inheritdoc />
    public abstract string Description { get; }

    /// <inheritdoc />
    public abstract bool IsReadOnly { get; }

    /// <summary>
    /// The gateway to the store.
    /// </summary>
    protected CreationGateway Gateway { get; }

    /// <summary>
    /// Names of all arguments of the tool.
    /// </summary>
    protected abstract string[] Properties { get; }

    /// <inheritdoc />
    public abstract JsonObject CreateInputSchema();

    /// <summary>
    /// Runs the tool with checked arguments.
    /// </summary>
    /// <param name="args">The arguments.</param>
    /// <param name="token">Cancellation.</param>
    protected abstract Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token);

    /// <summary>
    /// Short description of the target for the audit line (arguments that name the item).
    /// </summary>
    /// <param name="args">The arguments.</param>
    protected virtual string Target(ControlArgs args) => string.Empty;

    /// <inheritdoc />
    public async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        if (!IsReadOnly)
        {
            _gate.RequireControl();
        }

        var args = ControlArgs.From(arguments, Properties);
        if (IsReadOnly)
        {
            return await RunAsync(args, cancellationToken);
        }

        Gateway.TakeWriteToken();
        var target = Target(args);
        try
        {
            var result = await RunAsync(args, cancellationToken);
            Gateway.Audit.Info($"{Name} {target} ok");
            return result;
        }
        catch (Exception ex) when (ex is McpToolException or McpArgumentException or OperationCanceledException)
        {
            Gateway.Audit.Warning($"{Name} {target} refused: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Resolves a creation argument (id or name) against the store.
    /// </summary>
    protected static Creation FindCreation(GatewayScope scope, ControlArgs args, string key = "creation")
        => NavigateArgs.ResolveCreation(scope.Manager.Creations.ToList(), args.GetIdOrName(key) ?? throw new McpArgumentException($"Argument '{key}' is required."));

    /// <summary>
    /// Resolves a sequence argument (id or name) against the store.
    /// </summary>
    protected static Sequence FindSequence(GatewayScope scope, ControlArgs args, string key = "sequence")
        => NavigateArgs.ResolveSequence(scope.Manager.Sequences.ToList(), args.GetIdOrName(key) ?? throw new McpArgumentException($"Argument '{key}' is required."));

    /// <summary>
    /// Reads the input of an import or validate call: exactly one of <c>bundle</c> (object) and <c>json</c> (text).
    /// </summary>
    protected static BundleReadResult ReadInput(ControlArgs args)
    {
        var bundle = args.GetObject("bundle");
        var json = args.GetString("json");
        if ((bundle is null) == (json is null))
        {
            throw new McpArgumentException("Give exactly one of 'bundle' (an object) and 'json' (a text).");
        }

        return bundle is not null ? BundleReader.ReadObject(bundle) : BundleReader.ReadText(json!);
    }

    /// <summary>
    /// Parses a conflict mode argument.
    /// </summary>
    protected static ConflictMode Mode(ControlArgs args, string key)
        => args.GetString(key)?.ToLowerInvariant() switch
        {
            null or "rename" => ConflictMode.Rename,
            "replace" => ConflictMode.Replace,
            "skip" => ConflictMode.Skip,
            _ => throw new McpArgumentException($"Argument '{key}' must be rename, replace or skip."),
        };

    /// <summary>
    /// Schema of the <c>bundle</c> / <c>json</c> pair.
    /// </summary>
    protected static (string, JsonObject)[] InputSchema() =>
    [
        ("bundle", new JsonObject { ["type"] = "object", ["description"] = "A bc2-bundle (from export_creations / export_sequences), an app creation or sequence JSON, or an app share wrapper." }),
        ("json", ControlSchema.Text("The same as text (alternative to bundle).")),
    ];

    /// <summary>
    /// Schema of an id-or-name argument.
    /// </summary>
    protected static JsonObject IdOrName(string description) => new() { ["type"] = new JsonArray("string", "integer"), ["description"] = description };

    /// <summary>
    /// A JSON array of strings.
    /// </summary>
    protected static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode)v).ToArray());
}
