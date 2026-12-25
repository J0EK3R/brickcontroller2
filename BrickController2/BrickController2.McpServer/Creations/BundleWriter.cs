// DTO to JSON: the bundle text the export tools return.
using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// Writes bundles in the explicit v1 layout (see the README). Property order is fixed so equal content gives equal text.
/// </summary>
public static class BundleWriter
{
    /// <summary>
    /// Value of the <c>format</c> property.
    /// </summary>
    public const string Format = "bc2-bundle";

    /// <summary>
    /// Current bundle version.
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// Writes a whole bundle.
    /// </summary>
    /// <param name="bundle">The bundle.</param>
    /// <param name="exportedAt">Export time (UTC).</param>
    public static JsonObject ToJson(Bundle bundle, DateTimeOffset exportedAt) => new()
    {
        ["format"] = Format,
        ["version"] = Version,
        ["exportedAt"] = exportedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
        ["creations"] = new JsonArray(bundle.Creations.Select(c => (JsonNode)ToJson(c)).ToArray()),
        ["sequences"] = new JsonArray(bundle.Sequences.Select(s => (JsonNode)ToJson(s)).ToArray()),
    };

    /// <summary>
    /// Writes one creation.
    /// </summary>
    /// <param name="creation">The creation DTO.</param>
    public static JsonObject ToJson(BundleCreation creation) => new()
    {
        ["name"] = creation.Name,
        ["profiles"] = new JsonArray(creation.Profiles.Select(p => (JsonNode)new JsonObject
        {
            ["name"] = p.Name,
            ["events"] = new JsonArray(p.Events.Select(e => (JsonNode)new JsonObject
            {
                ["controllerId"] = e.ControllerId,
                ["eventType"] = e.EventType,
                ["eventCode"] = e.EventCode,
                ["actions"] = new JsonArray(e.Actions.Select(a => (JsonNode)ToJson(a)).ToArray()),
            }).ToArray()),
        }).ToArray()),
    };

    /// <summary>
    /// Writes one sequence.
    /// </summary>
    /// <param name="sequence">The sequence DTO.</param>
    public static JsonObject ToJson(BundleSequence sequence) => new()
    {
        ["name"] = sequence.Name,
        ["loop"] = sequence.Loop,
        ["interpolate"] = sequence.Interpolate,
        ["controlPoints"] = new JsonArray(sequence.Points.Select(p => (JsonNode)new JsonObject { ["value"] = Math.Round(p.Value, 6), ["durationMs"] = p.DurationMs }).ToArray()),
    };

    /// <summary>
    /// The text that stands for the content of a creation (without its name): two creations are identical when it is equal.
    /// </summary>
    /// <param name="creation">The creation DTO.</param>
    public static string Canonical(BundleCreation creation) => ToJson(creation)["profiles"]!.ToJsonString();

    /// <summary>
    /// Whether two sequences have the same content (name ignored); values are compared with a tolerance of 1e-6.
    /// </summary>
    /// <param name="a">One sequence.</param>
    /// <param name="b">The other sequence.</param>
    public static bool SameContent(BundleSequence a, BundleSequence b)
        => a.Loop == b.Loop && a.Interpolate == b.Interpolate && a.Points.Count == b.Points.Count
            && a.Points.Zip(b.Points).All(p => p.First.DurationMs == p.Second.DurationMs && Math.Abs(p.First.Value - p.Second.Value) <= 1e-6);

    private static JsonObject ToJson(BundleAction a) => new()
    {
        ["deviceId"] = a.DeviceId,
        ["channel"] = a.Channel,
        ["output"] = a.Output,
        ["invert"] = a.Invert,
        ["button"] = a.Button,
        ["axis"] = a.Axis,
        ["characteristic"] = a.Characteristic,
        ["maxOutputPercent"] = a.MaxOutputPercent,
        ["activeZonePercent"] = a.ActiveZonePercent,
        ["deadZonePercent"] = a.DeadZonePercent,
        ["maxServoAngle"] = a.MaxServoAngle,
        ["servoBaseAngle"] = a.ServoBaseAngle,
        ["stepperAngle"] = a.StepperAngle,
        ["sequence"] = a.Sequence,
        ["macroId"] = a.MacroId,
        ["macroChoice"] = ChoiceNode(a.MacroChoice),
    };

    // A macro choice is a JSON scalar; floats are rounded so 0.3f does not print as 0.30000001192.
    private static JsonNode? ChoiceNode(object? choice) => choice switch
    {
        null => null,
        string s => s,
        bool b => b,
        int i => i,
        float f => Math.Round((double)f, 6),
        _ => throw new InvalidOperationException("Unsupported macro choice."),
    };
}
