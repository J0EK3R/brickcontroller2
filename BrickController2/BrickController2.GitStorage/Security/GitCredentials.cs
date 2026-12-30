// The secret material of a login: kept together so one secret store entry holds everything.
using System;

namespace BrickController2.GitStorage.Security;

/// <summary>
/// Kind of login.
/// </summary>
public enum GitLoginKind
{
    /// <summary>Fine-grained personal access token pasted by the user (login A).</summary>
    AccessToken,

    /// <summary>User-to-server token of the GitHub App from the device flow (login B).</summary>
    GitHubApp,
}

/// <summary>
/// The stored credentials. <see cref="ToString"/> never prints a token.
/// </summary>
/// <param name="Kind">Which login produced them.</param>
/// <param name="AccessToken">The token sent to GitHub.</param>
/// <param name="RefreshToken">Refresh token of the GitHub App login (null for access tokens and non-expiring app tokens).</param>
/// <param name="AccessExpiresAt">When the access token expires (null: never).</param>
/// <param name="RefreshExpiresAt">When the refresh token expires (null: never or none).</param>
public sealed record GitCredentials(
    GitLoginKind Kind,
    string AccessToken,
    string? RefreshToken = null,
    DateTimeOffset? AccessExpiresAt = null,
    DateTimeOffset? RefreshExpiresAt = null)
{
    /// <summary>
    /// Whether this is a classic personal access token (<c>ghp_...</c>), which has far more power than needed.
    /// </summary>
    public bool IsClassicToken => AccessToken.StartsWith("ghp_", StringComparison.Ordinal);

    /// <inheritdoc />
    public override string ToString() => $"GitCredentials({Kind}, ***)";
}
