// Limits the log forwarding to a fixed number of messages per second.
using System;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Fixed one-second window limiter (default 20 messages per second). Excess messages are dropped and counted;
/// the count of the finished window is handed back so the caller can publish one summary.
/// </summary>
public sealed class LogRateLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time;
    private readonly int _limit;
    private readonly object _lock = new();
    private long _windowStart;
    private int _count;
    private int _dropped;
    private bool _started;

    /// <summary>
    /// Creates the limiter.
    /// </summary>
    /// <param name="time">Monotonic clock.</param>
    /// <param name="limit">Messages allowed per second.</param>
    public LogRateLimiter(TimeProvider time, int limit = 20)
    {
        _time = time;
        _limit = limit;
    }

    /// <summary>
    /// Asks for permission to publish one message.
    /// </summary>
    /// <param name="droppedInPreviousWindow">Number of messages refused in the window that just ended (0 if the window continues).</param>
    /// <returns>True when the message may be published.</returns>
    public bool TryAcquire(out int droppedInPreviousWindow)
    {
        lock (_lock)
        {
            droppedInPreviousWindow = 0;
            var now = _time.GetTimestamp();
            if (!_started || _time.GetElapsedTime(_windowStart, now) >= Window)
            {
                droppedInPreviousWindow = _dropped;
                _started = true;
                _windowStart = now;
                _count = 0;
                _dropped = 0;
            }

            if (_count < _limit)
            {
                _count++;
                return true;
            }

            _dropped++;
            return false;
        }
    }
}
