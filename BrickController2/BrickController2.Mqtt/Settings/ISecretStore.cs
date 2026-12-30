// Storage abstraction for the broker password.
namespace BrickController2.Mqtt.Settings;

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
    /// Stores the secret (an empty text removes it).
    /// </summary>
    /// <param name="secret">The secret to store.</param>
    void Write(string secret);
}
