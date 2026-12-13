// Delay sequence between connection attempts: 1, 2, 4 ... 60 seconds with +-20 % jitter.
using System;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// Exponential backoff with jitter. Not thread safe (used by the single connection loop only).
/// </summary>
public sealed class ReconnectBackoff
{
    /// <summary>
    /// Longest delay before jitter.
    /// </summary>
    public static readonly TimeSpan Max = TimeSpan.FromSeconds(60);

    private readonly Func<double> _random;
    private int _failures;

    /// <summary>
    /// Creates the backoff.
    /// </summary>
    /// <param name="random">Returns a number in [0, 1); replaced in tests.</param>
    public ReconnectBackoff(Func<double> random)
    {
        _random = random;
    }

    /// <summary>
    /// Returns the delay before the next attempt and counts the failure.
    /// </summary>
    public TimeSpan Next()
    {
        var seconds = Math.Min(Max.TotalSeconds, Math.Pow(2, Math.Min(_failures, 10)));
        _failures++;
        var jitter = 0.8 + (_random() * 0.4); // 0.8 .. 1.2
        return TimeSpan.FromSeconds(seconds * jitter);
    }

    /// <summary>
    /// Starts the sequence again (after a successful connection).
    /// </summary>
    public void Reset() => _failures = 0;
}
