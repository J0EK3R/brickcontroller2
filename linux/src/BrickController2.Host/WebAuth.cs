// WebAuth: token check, signed session cookie and login throttling for the web UI.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace BrickController2.Host;

/// <summary>
/// The token is exchanged for a stateless session cookie (expiry + HMAC keyed from the token). Replacing the token
/// invalidates every session. Failed logins are limited per client address.
/// </summary>
public sealed class WebAuth
{
    /// <summary>
    /// Name of the session cookie.
    /// </summary>
    public const string CookieName = "bc2_session";

    /// <summary>
    /// Lifetime of a session.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private const int MaxFailures = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);

    // token and derived key as one immutable value: a replacement swaps it atomically
    private sealed record State(string? Token, byte[]? Key);

    private volatile State _state;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, Queue<DateTimeOffset>> _failures = [];
    private readonly object _lock = new();

    /// <summary>
    /// Creates the authenticator; a null token switches authentication off.
    /// </summary>
    /// <param name="token">The access token, or null.</param>
    /// <param name="time">Clock, replaceable in tests.</param>
    public WebAuth(string? token, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _state = Make(token);
    }

    /// <summary>
    /// True when a token is required.
    /// </summary>
    public bool Required => _state.Token is not null;

    /// <summary>
    /// Replaces the token; cookies signed with the old one stop working.
    /// </summary>
    public void SetToken(string? token) => _state = Make(token);

    /// <summary>
    /// Constant time token comparison (true when no token is required).
    /// </summary>
    public bool TokenMatches(string supplied) => _state.Token is not { } token
        || CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(supplied)), SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// A new session cookie value.
    /// </summary>
    public string IssueCookie()
    {
        var expiry = (_time.GetUtcNow() + Lifetime).ToUnixTimeSeconds().ToString();
        return expiry + "." + Sign(_state, expiry);
    }

    /// <summary>
    /// True when the cookie value is genuine and not expired (always true without a token).
    /// </summary>
    public bool CookieValid(string? cookie)
    {
        var state = _state; // one consistent token / key pair for the whole check
        if (state.Token is null)
        {
            return true;
        }

        var parts = cookie?.Split('.');
        if (parts is not { Length: 2 } || !long.TryParse(parts[0], out var expiry))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(state, parts[0])), Encoding.ASCII.GetBytes(parts[1]))
            && expiry > _time.GetUtcNow().ToUnixTimeSeconds();
    }

    /// <summary>
    /// True when the client used up its failed login attempts of the last minute.
    /// </summary>
    public bool IsThrottled(string client)
    {
        lock (_lock)
        {
            var count = Recent(client).Count;
            if (count == 0)
            {
                _failures.Remove(client); // idle clients must not accumulate
            }

            return count >= MaxFailures;
        }
    }

    /// <summary>
    /// Remembers a failed login.
    /// </summary>
    public void RecordFailure(string client)
    {
        lock (_lock)
        {
            Recent(client).Enqueue(_time.GetUtcNow());
        }
    }

    /// <summary>
    /// Failures of the client inside the window (older ones are dropped).
    /// </summary>
    private Queue<DateTimeOffset> Recent(string client)
    {
        if (!_failures.TryGetValue(client, out var queue))
        {
            _failures[client] = queue = new Queue<DateTimeOffset>();
        }

        while (queue.Count > 0 && _time.GetUtcNow() - queue.Peek() > FailureWindow)
        {
            queue.Dequeue();
        }

        return queue;
    }

    private static State Make(string? token) => new(token,
        token is null ? null : HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), "brickcontroller2 web session v1"u8));

    private static string Sign(State state, string value) => Convert.ToHexString(HMACSHA256.HashData(state.Key!, Encoding.ASCII.GetBytes(value)));
}
