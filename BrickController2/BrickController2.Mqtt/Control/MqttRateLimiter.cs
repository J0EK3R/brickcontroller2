// Token bucket for incoming control messages.
using System;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// Token bucket: <c>perSecond</c> tokens per second, at most <c>perSecond</c> stored (the burst). Thread-safe.
/// Time comes from a <see cref="TimeProvider"/> so tests use a fake clock.
/// </summary>
public sealed class MqttRateLimiter
{
    private readonly TimeProvider _time;
    private readonly int _perSecond;
    private readonly object _lock = new();
    private double _tokens;
    private long _last;

    /// <summary>
    /// Creates a full bucket.
    /// </summary>
    /// <param name="time">Clock.</param>
    /// <param name="perSecond">Refill rate and bucket size.</param>
    public MqttRateLimiter(TimeProvider time, int perSecond)
    {
        _time = time;
        _perSecond = perSecond;
        _tokens = perSecond;
        _last = time.GetTimestamp();
    }

    /// <summary>
    /// Takes one token.
    /// </summary>
    /// <returns>False when the bucket is empty (the message must be dropped).</returns>
    public bool TryTake()
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            _tokens = Math.Min(_perSecond, _tokens + _time.GetElapsedTime(_last, now).TotalSeconds * _perSecond);
            _last = now;
            if (_tokens < 1)
            {
                return false;
            }

            _tokens -= 1;
            return true;
        }
    }

    /// <summary>
    /// Refills the bucket (a new session starts).
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _tokens = _perSecond;
            _last = _time.GetTimestamp();
        }
    }
}
