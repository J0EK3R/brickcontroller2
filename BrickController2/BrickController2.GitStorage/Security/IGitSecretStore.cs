// Storage of the login secrets.
using System.Threading.Tasks;

namespace BrickController2.GitStorage.Security;

/// <summary>
/// Persistent storage of the credentials. The credentials are one bundle under one key; they never go into the
/// preferences (except the documented fallback), the sync state file, exports, MCP output or logs.
/// </summary>
public interface IGitSecretStore
{
    /// <summary>
    /// False when the platform has no encrypted storage and the credentials are kept unencrypted (shown to the user).
    /// </summary>
    bool IsEncrypted { get; }

    /// <summary>
    /// Reads the credentials.
    /// </summary>
    /// <returns>The credentials, or null when nobody is signed in.</returns>
    Task<GitCredentials?> LoadAsync();

    /// <summary>
    /// Stores the credentials (replaces older ones).
    /// </summary>
    /// <param name="credentials">The credentials.</param>
    Task SaveAsync(GitCredentials credentials);

    /// <summary>
    /// Removes the credentials.
    /// </summary>
    Task ClearAsync();
}
