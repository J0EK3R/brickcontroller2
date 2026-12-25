// Reading and checking the control points of a tool call.
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Parses the <c>controlPoints</c> argument of <c>create_sequence</c> and <c>update_sequence</c>.
/// </summary>
public static class SequenceArgs
{
    /// <summary>
    /// Reads and validates the points (value -1..1, duration 1..60000 ms, at most 500 points and 600 s in total).
    /// </summary>
    /// <param name="args">The tool arguments.</param>
    /// <param name="required">Whether at least one point is needed.</param>
    /// <returns>The points, or null when the argument is absent.</returns>
    public static List<BundlePoint>? ReadPoints(ControlArgs args, bool required)
    {
        var items = args.GetObjectArray("controlPoints", BundleLimits.MaxPoints, "value", "durationMs");
        if (items is null)
        {
            return required ? throw new McpArgumentException("Argument 'controlPoints' is required.") : null;
        }

        if (required && items.Length == 0)
        {
            throw new McpArgumentException("Argument 'controlPoints' needs at least one point.");
        }

        var points = items.Select(item => item.Has("durationMs")
            ? new BundlePoint(System.Math.Round(item.GetRequiredNumber("value", -1, 1), 6), item.GetInt("durationMs", 0, 1, BundleLimits.MaxPointDurationMs))
            : throw new McpArgumentException("Every control point needs 'value' and 'durationMs'.")).ToList();
        BundleReader.ValidatePoints(points, "controlPoints");
        return points;
    }

    /// <summary>
    /// Schema of the <c>controlPoints</c> argument.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    public static JsonObject Schema(string description) => ControlSchema.Array(
        description,
        ControlSchema.Object(
            ["value", "durationMs"],
            ("value", ControlSchema.Number("Output value -1..1 (a servo channel: position).", -1, 1)),
            ("durationMs", ControlSchema.Integer("How long the point lasts, 1..60000 ms.", 1, BundleLimits.MaxPointDurationMs))),
        1,
        BundleLimits.MaxPoints);
}
