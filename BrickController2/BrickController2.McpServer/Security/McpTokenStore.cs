// Generates, caches and regenerates the bearer token of the MCP server.
using System;
using System.Security.Cryptography;

namespace BrickController2.McpServer.Security;

/// <summary>
/// Provides the bearer token that clients must send. The token is created lazily (so a server that is never
/// enabled never creates one) with 32 random bytes encoded as Base64Url.
/// </summary>
public interface IMcpTokenStore
{
    /// <summary>
    /// Returns the current token, creating and storing it on first use.
    /// </summary>
    string GetToken();

    /// <summary>
    /// Replaces the token by a new random one; clients that use the old token are rejected from now on.
    /// </summary>
    /// <returns>The new token.</returns>
    string Regenerate();
}

/// <inheritdoc />
public sealed class McpTokenStore : IMcpTokenStore
{
    private readonly ISecretStore _store;
    private readonly object _lock = new();
    private string? _token;

    /// <summary>
    /// Creates the token store.
    /// </summary>
    /// <param name="store">Where the token is persisted.</param>
    public McpTokenStore(ISecretStore store)
    {
        _store = store;
    }

    /// <inheritdoc />
    public string GetToken()
    {
        lock (_lock)
        {
            return _token ??= _store.Read() ?? CreateAndStore();
        }
    }

    /// <inheritdoc />
    public string Regenerate()
    {
        lock (_lock)
        {
            return _token = CreateAndStore();
        }
    }

    private string CreateAndStore()
    {
        var token = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        _store.Write(token);
        return token;
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
