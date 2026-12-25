// Value of a sequence at a point in time.
using System.Collections.Generic;

namespace BrickController2.McpServer.Control.Sequences;

/// <summary>
/// Pure function that tells which output value a sequence has after some milliseconds. It is a copy of the maths of
/// <c>BrickController2.BusinessLogic.SequencePlayer.ProcessSequence</c> (same segment search, same behaviour of the last
/// segment), without the device access: the player writes straight to the device (no lease, no time limit, no ownership
/// check), so the MCP test run cannot reuse it and must not drift from it.
/// </summary>
public static class SequenceSampler
{
    /// <summary>
    /// Total duration of the points.
    /// </summary>
    /// <param name="points">The points.</param>
    public static int TotalMs(IReadOnlyList<(float Value, int DurationMs)> points)
    {
        var total = 0;
        foreach (var point in points)
        {
            total += point.DurationMs;
        }

        return total;
    }

    /// <summary>
    /// Value of the sequence at <paramref name="elapsedMs"/>.
    /// </summary>
    /// <param name="points">The control points.</param>
    /// <param name="loop">Whether the sequence repeats.</param>
    /// <param name="interpolate">Whether the value glides between the points.</param>
    /// <param name="elapsedMs">Time since the start.</param>
    /// <param name="value">The value (0 when the sequence is over).</param>
    /// <returns>False when the sequence is over (no points, no duration, or not looping and finished).</returns>
    public static bool TryValueAt(IReadOnlyList<(float Value, int DurationMs)> points, bool loop, bool interpolate, int elapsedMs, out float value)
    {
        value = 0;
        var total = TotalMs(points);
        if (points.Count == 0 || total == 0 || (!loop && total <= elapsedMs))
        {
            return false;
        }

        var sequenceTimeMs = elapsedMs - ((elapsedMs / total) * total);
        var point1 = points[0];
        (float Value, int DurationMs)? point2 = point1;
        var point1Start = 0;
        for (var i = 1; i <= points.Count; i++)
        {
            point2 = i < points.Count ? points[i] : loop ? points[0] : point1;
            var point2Start = point1Start + point1.DurationMs;
            if (point1Start <= sequenceTimeMs && sequenceTimeMs < point2Start)
            {
                break;
            }

            point1 = point2.Value;
            point1Start = point2Start;
            point2 = null;
        }

        value = point1.Value;
        if (interpolate)
        {
            var value2 = point2?.Value ?? point1.Value;
            var relative = (float)(sequenceTimeMs - point1Start);
            if (relative != 0 && point1.DurationMs != 0)
            {
                value = point1.Value + ((relative / point1.DurationMs) * (value2 - point1.Value));
            }
        }

        return true;
    }
}
