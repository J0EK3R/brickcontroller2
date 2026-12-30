// Storage abstraction for the bearer token.
namespace BrickController2.McpServer.Security;

/// <summary>
/// Persistent storage of one secret string.
/// </summary>
public interface ISecretStore
{
    /// <summary>
    /// Reads the stored secret.
    /// </summary>
    /// <returns>The secret, or null when none is stored.</returns>
    string? Read();

    /// <summary>
    /// Stores the secret.
    /// </summary>
    /// <param name="secret">The secret to store.</param>
    void Write(string secret);
}
