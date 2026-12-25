// Tool update_sequence.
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
/// Changes only the given fields of a sequence. A rename also rewrites the actions of the creations that play it (the app
/// does that), and the answer reports them.
/// </summary>
public sealed class UpdateSequenceTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public UpdateSequenceTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "update_sequence";

    /// <inheritdoc />
    public override string Description =>
        "Changes a sequence (needs 'allow control'): sequence = id or name, and any of name, loop, interpolate, controlPoints (replaced as a whole). Fields that are not given stay as they are. "
        + "A new name must not exist (case-insensitive; changing only the case is fine); the actions of all creations that play the sequence are rewritten to the new name and reported in referencesUpdated[] (creation, profile, actions). "
        + "Refused with item_in_use (open in the sequence editor, played by a creation in the player, a creation that uses it is open in an editor when renaming), sequence_running (a test run is active), name_taken, invalid_name, limit_exceeded, store_failed (nothing changed) "
        + "and partial_write (the sequence was renamed but some actions could not be rewritten). Answer: sequence (full), changed[], referencesUpdated[].";

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    protected override string[] Properties => ["sequence", "name", "loop", "interpolate", "controlPoints"];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["sequence"],
        ("sequence", IdOrName("Sequence id or name.")),
        ("name", ControlSchema.Text("New name.", BundleLimits.MaxNameChars)),
        ("loop", ControlSchema.Boolean("Start again after the last point.", false)),
        ("interpolate", ControlSchema.Boolean("Glide between the points.", false)),
        ("controlPoints", SequenceArgs.Schema("All points of the sequence in order (replaces the old ones).")));

    /// <inheritdoc />
    protected override string Target(ControlArgs args) => $"sequence={args.GetIdOrName("sequence")}";

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token)
    {
        var newName = args.Has("name") ? NameResolver.Clean(args.GetString("name"), "name") : null;
        var points = SequenceArgs.ReadPoints(args, required: false);
        if (newName is null && points is null && !args.Has("loop") && !args.Has("interpolate"))
        {
            throw new McpArgumentException("Give at least one of name, loop, interpolate and controlPoints.");
        }

        return Gateway.RunAsync(
            async scope =>
            {
                var sequence = FindSequence(scope, args);
                var oldName = sequence.Name;
                var name = newName ?? oldName;
                var loop = args.GetBool("loop", sequence.Loop);
                var interpolate = args.GetBool("interpolate", sequence.Interpolate);
                var changed = Changed(sequence, name, loop, interpolate, points);
                if (changed.Count == 0)
                {
                    return Describe(scope, sequence, changed, []);
                }

                var renaming = name != oldName;
                scope.RequireSequenceFree(sequence, renaming);
                if (renaming && scope.Manager.Sequences.Any(s => s != sequence && NameResolver.Same(s.Name, name)))
                {
                    throw ControlErrors.Make(ControlErrors.NameTaken, $"Another sequence is already named '{name}'.");
                }

                var references = renaming ? References(scope.Manager.Creations, oldName) : [];
                await WriteAsync(scope, sequence, name, loop, interpolate, points, references);
                return Describe(scope, sequence, changed, references);
            },
            needOpenItems: true,
            token);
    }

    private static List<string> Changed(Sequence sequence, string name, bool loop, bool interpolate, List<BundlePoint>? points)
    {
        var changed = new List<string>();
        if (name != sequence.Name)
        {
            changed.Add("name");
        }

        if (loop != sequence.Loop)
        {
            changed.Add("loop");
        }

        if (interpolate != sequence.Interpolate)
        {
            changed.Add("interpolate");
        }

        if (points is not null && !BundleWriter.SameContent(ModelMapper.FromModel(sequence), Dto(sequence.Loop, sequence.Interpolate, points)))
        {
            changed.Add("controlPoints");
        }

        return changed;
    }

    private static BundleSequence Dto(bool loop, bool interpolate, IEnumerable<BundlePoint> points)
    {
        var dto = new BundleSequence { Loop = loop, Interpolate = interpolate };
        dto.Points.AddRange(points);
        return dto;
    }

    // The actions the app's rename cascade rewrites: every action that carries the old name.
    private static List<(Creation Creation, ControllerProfile Profile, ControllerAction Action)> References(IEnumerable<Creation> creations, string oldName)
        => creations.SelectMany(c => c.ControllerProfiles.SelectMany(p => p.ControllerEvents.SelectMany(e => e.ControllerActions)
            .Where(a => a.SequenceName == oldName).Select(a => (Creation: c, Profile: p, Action: a)))).ToList();

    private static async Task WriteAsync(GatewayScope scope, Sequence sequence, string name, bool loop, bool interpolate, List<BundlePoint>? points, List<(Creation Creation, ControllerProfile Profile, ControllerAction Action)> references)
    {
        var (oldName, oldLoop, oldInterpolate, oldPoints) = (sequence.Name, sequence.Loop, sequence.Interpolate, sequence.ControlPoints);
        var newPoints = points is null ? oldPoints.Select(p => new SequenceControlPoint { Value = p.Value, DurationMs = p.DurationMs }).ToList() : ModelMapper.ToPoints(Dto(loop, interpolate, points)).ToList();
        try
        {
            await scope.Manager.UpdateSequenceAsync(sequence, name, loop, interpolate, newPoints);
        }
        catch (Exception ex)
        {
            // The app changes an action in memory before it writes it, so one action more than was stored may show the new name.
            if (references.Any(r => r.Action.SequenceName != oldName))
            {
                throw ControlErrors.Make(
                    ControlErrors.PartialWrite,
                    $"The sequence is now named '{name}', but updating its {references.Count} actions failed part way ({ex.Message}); some may still point to '{oldName}'. Check with validate_creation or rename the sequence back.");
            }

            // Nothing was rewritten: the app changed the in-memory object before the write, so the old values are put back.
            (sequence.Name, sequence.Loop, sequence.Interpolate, sequence.ControlPoints) = (oldName, oldLoop, oldInterpolate, oldPoints);
            throw ControlErrors.Make(ControlErrors.StoreFailed, $"The sequence could not be stored ({ex.Message}); nothing was changed.");
        }
    }

    private static JsonObject Describe(GatewayScope scope, Sequence sequence, List<string> changed, List<(Creation Creation, ControllerProfile Profile, ControllerAction Action)> references)
        => new()
        {
            ["sequence"] = SequenceJson.Describe(sequence, scope.Manager.Creations.ToList(), withPoints: true),
            ["changed"] = Strings(changed),
            ["referencesUpdated"] = new JsonArray(references.GroupBy(r => (r.Creation.Name, r.Profile.Name))
                .Select(g => (JsonNode)new JsonObject { ["creation"] = g.Key.Item1, ["profile"] = g.Key.Item2, ["actions"] = g.Count() }).ToArray()),
        };
}
