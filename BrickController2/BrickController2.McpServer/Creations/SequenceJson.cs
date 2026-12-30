// JSON description of stored sequences for the tool answers.
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using BrickController2.CreationManagement;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// Describes sequences for the answers of the sequence tools.
/// </summary>
public static class SequenceJson
{
    /// <summary>
    /// Describes a sequence.
    /// </summary>
    /// <param name="sequence">The sequence.</param>
    /// <param name="creations">All creations (for <c>usedBy</c>).</param>
    /// <param name="withPoints">Whether the control points are listed.</param>
    public static JsonObject Describe(Sequence sequence, IEnumerable<Creation> creations, bool withPoints)
    {
        var points = (sequence.ControlPoints ?? []).ToList();
        var json = new JsonObject
        {
            ["id"] = sequence.Id,
            ["name"] = sequence.Name,
            ["loop"] = sequence.Loop,
            ["interpolate"] = sequence.Interpolate,
            ["points"] = points.Count,
            ["totalDurationMs"] = (int)System.Math.Min(points.Sum(p => (long)p.DurationMs), int.MaxValue),
            ["usedBy"] = UsedBy(sequence.Name, creations),
        };
        if (withPoints)
        {
            json["controlPoints"] = new JsonArray(points.Select(p => (JsonNode)new JsonObject { ["value"] = System.Math.Round((double)p.Value, 6), ["durationMs"] = p.DurationMs }).ToArray());
        }

        return json;
    }

    /// <summary>
    /// The creation / profile pairs that play the sequence.
    /// </summary>
    /// <param name="sequenceName">Sequence name.</param>
    /// <param name="creations">All creations.</param>
    public static JsonArray UsedBy(string sequenceName, IEnumerable<Creation> creations)
        => new(CreationQueries.UsedBy(creations, sequenceName).Select(u => (JsonNode)new JsonObject { ["creation"] = u.Creation, ["profile"] = u.Profile }).ToArray());
}
