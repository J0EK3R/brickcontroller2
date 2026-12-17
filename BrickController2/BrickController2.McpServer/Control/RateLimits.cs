// Token bucket rate limits per device.
using System;
using System.Collections.Concurrent;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Classic token bucket on a <see cref="TimeProvider"/> (testable with a fake clock).
/// </summary>
public sealed class TokenBucket
{
    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly double _capacity;
    private readonly double _perSecond;
    private double _tokens;
    private long _last;

    /// <summary>
    /// Creates a full bucket.
    /// </summary>
    /// <param name="time">Clock.</param>
    /// <param name="capacity">Burst size.</param>
    /// <param name="perSecond">Refill rate.</param>
    public TokenBucket(TimeProvider time, double capacity, double perSecond)
    {
        _time = time;
        _capacity = capacity;
        _perSecond = perSecond;
        _tokens = capacity;
        _last = time.GetTimestamp();
    }

    /// <summary>
    /// Takes tokens when available.
    /// </summary>
    /// <param name="count">Number of tokens.</param>
    /// <param name="retryAfterMs">When refused: milliseconds until enough tokens exist.</param>
    /// <returns>True when the tokens were taken.</returns>
    public bool TryTake(double count, out int retryAfterMs)
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            _tokens = Math.Min(_capacity, _tokens + (_time.GetElapsedTime(_last, now).TotalSeconds * _perSecond));
            _last = now;
            if (_tokens >= count)
            {
                _tokens -= count;
                retryAfterMs = 0;
                return true;
            }

            retryAfterMs = (int)Math.Ceiling((count - _tokens) / _perSecond * 1000);
            return false;
        }
    }
}

/// <summary>
/// One <see cref="TokenBucket"/> per key (device id).
/// </summary>
public sealed class KeyedRateLimit
{
    private readonly ConcurrentDictionary<string, TokenBucket> _buckets = new();
    private readonly Func<TokenBucket> _factory;

    /// <summary>
    /// Creates the limiter.
    /// </summary>
    /// <param name="factory">Creates the bucket of a new key.</param>
    public KeyedRateLimit(Func<TokenBucket> factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// Takes tokens of the key's bucket.
    /// </summary>
    /// <param name="key">Device id.</param>
    /// <param name="count">Number of tokens.</param>
    /// <param name="retryAfterMs">When refused: milliseconds until enough tokens exist.</param>
    public bool TryTake(string key, double count, out int retryAfterMs)
        => _buckets.GetOrAdd(key, _ => _factory()).TryTake(count, out retryAfterMs);
}
