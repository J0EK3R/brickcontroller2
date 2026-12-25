// SequenceDraft: the editable copy of a sequence (name, loop, interpolate, control points) with the app's validation rules.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;

namespace BrickController2.Web.Services;

/// <summary>
/// Editable copy of a <see cref="Sequence"/>. Edits never touch the stored sequence until <see cref="SaveAsync"/>.
/// </summary>
public sealed class SequenceDraft
{
    /// <summary>
    /// Shortest step duration the app accepts (ms).
    /// </summary>
    public const int MinDurationMs = 300;

    /// <summary>
    /// Longest step duration the app accepts (ms).
    /// </summary>
    public const int MaxDurationMs = 10000;

    /// <summary>
    /// Creates the draft from a stored sequence.
    /// </summary>
    /// <param name="source">The sequence.</param>
    public SequenceDraft(Sequence source)
    {
        Source = source;
        Name = source.Name;
        Loop = source.Loop;
        Interpolate = source.Interpolate;
        Points = source.ControlPoints.Select(p => new Point(Math.Round(p.Value * 100), p.DurationMs)).ToList();
    }

    /// <summary>
    /// One step: value in percent (-100..100) and its duration.
    /// </summary>
    public sealed class Point(double percent, int durationMs)
    {
        /// <summary>
        /// Output value in percent.
        /// </summary>
        public double Percent { get; set; } = percent;

        /// <summary>
        /// Duration in milliseconds.
        /// </summary>
        public int DurationMs { get; set; } = durationMs;
    }

    /// <summary>
    /// The stored sequence.
    /// </summary>
    public Sequence Source { get; }

    /// <summary>
    /// Name of the sequence.
    /// </summary>
    public string Name { get; set; }

    /// <summary>
    /// Repeat after the last step.
    /// </summary>
    public bool Loop { get; set; }

    /// <summary>
    /// Blend smoothly between the steps.
    /// </summary>
    public bool Interpolate { get; set; }

    /// <summary>
    /// The steps in order.
    /// </summary>
    public List<Point> Points { get; }

    /// <summary>
    /// Total duration of all steps (ms).
    /// </summary>
    public int TotalMs => Points.Sum(p => p.DurationMs);

    /// <summary>
    /// Appends a step (0 %, one second).
    /// </summary>
    public void AddPoint() => Points.Add(new Point(0, 1000));

    /// <summary>
    /// Moves a step by one position (-1 up, +1 down); ignored at the ends.
    /// </summary>
    /// <param name="index">Index of the step.</param>
    /// <param name="delta">-1 or +1.</param>
    public void Move(int index, int delta)
    {
        var target = index + delta;
        if (index < 0 || index >= Points.Count || target < 0 || target >= Points.Count)
        {
            return;
        }

        (Points[index], Points[target]) = (Points[target], Points[index]);
    }

    /// <summary>
    /// Checks the draft; returns the first problem or null.
    /// </summary>
    /// <param name="nameTaken">True when another sequence already has the name.</param>
    public string? Validate(bool nameTaken)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return UiText.Key("The name must not be empty.");
        }

        if (nameTaken)
        {
            return UiText.Key("A sequence with this name already exists.");
        }

        var bad = Points.FindIndex(p => p.DurationMs is < MinDurationMs or > MaxDurationMs);
        if (bad >= 0)
        {
            return $"Step {bad + 1}: the duration must be {MinDurationMs}-{MaxDurationMs} ms.";
        }

        return Points.Any(p => p.Percent is < -100 or > 100) ? UiText.Key("Values must be between -100 and 100 %.") : null;
    }

    /// <summary>
    /// Stores the draft in the sequence.
    /// </summary>
    /// <param name="creations">The creation manager.</param>
    public Task SaveAsync(ICreationManager creations) => creations.UpdateSequenceAsync(Source, Name.Trim(), Loop, Interpolate,
        Points.Select(p => new SequenceControlPoint { Value = (float)(p.Percent / 100.0), DurationMs = p.DurationMs }).ToList());
}
