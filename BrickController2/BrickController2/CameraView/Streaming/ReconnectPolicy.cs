// Back-off schedule for reconnecting a lost stream.
using System;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Delays between connection attempts: 0.5 s, 1 s, 2 s, then 3 s at most; reset after a good frame.
/// </summary>
public sealed class ReconnectPolicy
{
    private static readonly TimeSpan[] DefaultSteps =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(3),
    ];

    private readonly TimeSpan[] _steps;
    private int _attempt;

    /// <summary>
    /// Creates the policy with the given delays (the last one repeats); without arguments the default schedule is used.
    /// </summary>
    public ReconnectPolicy(params TimeSpan[] steps)
    {
        _steps = steps.Length > 0 ? steps : DefaultSteps;
    }

    /// <summary>
    /// Returns the delay before the next attempt and advances the schedule.
    /// </summary>
    public TimeSpan NextDelay()
    {
        var delay = _steps[Math.Min(_attempt, _steps.Length - 1)];
        _attempt++;
        return delay;
    }

    /// <summary>
    /// Starts the schedule over (call after a frame arrived).
    /// </summary>
    public void Reset() => _attempt = 0;
}
