// Request authorization: bearer token (constant time), Origin check and failure throttling.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace BrickController2.McpServer.Security;

/// <summary>
/// Result of <see cref="McpAuthenticator.Authorize"/>.
/// </summary>
public enum AuthStatus
{
    /// <summary>
    /// The request may proceed.
    /// </summary>
    Ok,

    /// <summary>
    /// Missing or wrong token (HTTP 401).
    /// </summary>
    Unauthorized,

    /// <summary>
    /// Origin not allowed (HTTP 403).
    /// </summary>
    Forbidden,

    /// <summary>
    /// Too many failures from this address (HTTP 429).
    /// </summary>
    TooManyRequests,
}

/// <summary>
/// Decides whether a request is allowed. Failures never log the token.
/// </summary>
public sealed class McpAuthenticator
{
    private const int MaxFailures = 5;
    private const int MaxTrackedClients = 1000;
    private static readonly TimeSpan BlockDuration = TimeSpan.FromSeconds(30);

    private readonly IMcpTokenStore _tokens;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, (int Failures, long BlockedAt)> _failures = [];

    /// <summary>
    /// Creates the authenticator.
    /// </summary>
    /// <param name="tokens">Source of the valid token.</param>
    /// <param name="time">Clock for the throttle.</param>
    public McpAuthenticator(IMcpTokenStore tokens, TimeProvider time)
    {
        _tokens = tokens;
        _time = time;
    }

    /// <summary>
    /// Checks one request.
    /// </summary>
    /// <param name="authorizationHeader">Value of the <c>Authorization</c> header, or null.</param>
    /// <param name="originHeader">Value of the <c>Origin</c> header, or null.</param>
    /// <param name="hostHeader">Value of the <c>Host</c> header, or null.</param>
    /// <param name="remoteAddress">Address of the client (throttle key).</param>
    public AuthStatus Authorize(string? authorizationHeader, string? originHeader, string? hostHeader, string remoteAddress)
    {
        if (!IsOriginAllowed(originHeader, hostHeader))
        {
            return AuthStatus.Forbidden;
        }

        lock (_lock)
        {
            if (IsBlocked(remoteAddress))
            {
                return AuthStatus.TooManyRequests;
            }

            if (HasValidToken(authorizationHeader))
            {
                _failures.Remove(remoteAddress);
                return AuthStatus.Ok;
            }

            RegisterFailure(remoteAddress);
            return AuthStatus.Unauthorized;
        }
    }

    // Browsers always send Origin; allowing only loopback or the host the request was addressed to blocks DNS rebinding.
    // Non-browser clients (Claude Code) send no Origin at all.
    private static bool IsOriginAllowed(string? origin, string? hostHeader)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        // Uri parsing handles "host:port" as well as IPv6 literals like "[::1]:8765".
        var hostName = hostHeader is not null && Uri.TryCreate("http://" + hostHeader, UriKind.Absolute, out var hostUri) ? hostUri.Host : null;
        return originUri.IsLoopback || string.Equals(originUri.Host, hostName, StringComparison.OrdinalIgnoreCase);
    }

    private bool HasValidToken(string? header)
    {
        const string prefix = "Bearer ";
        if (header is null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Hash both sides first: FixedTimeEquals then always compares equally long values (no length leak).
        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(header[prefix.Length..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(_tokens.GetToken()));
        return CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private bool IsBlocked(string remoteAddress)
    {
        if (!_failures.TryGetValue(remoteAddress, out var entry) || entry.Failures < MaxFailures)
        {
            return false;
        }

        if (_time.GetElapsedTime(entry.BlockedAt) < BlockDuration)
        {
            return true;
        }

        // The block expired: give the client a fresh set of attempts.
        _failures.Remove(remoteAddress);
        return false;
    }

    private void RegisterFailure(string remoteAddress)
    {
        if (_failures.Count >= MaxTrackedClients)
        {
            // Bound the memory; an attacker rotating addresses only gets fresh counters.
            _failures.Clear();
        }

        _failures.TryGetValue(remoteAddress, out var entry);
        var failures = entry.Failures + 1;
        _failures[remoteAddress] = (failures, failures >= MaxFailures ? _time.GetTimestamp() : 0);
    }
}
