// Secret storage backed by MAUI SecureStorage with a fallback to the app preferences.
using System;
using System.Threading.Tasks;
using BrickController2.UI.Services.Preferences;
using Microsoft.Maui.Storage;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Stores the broker password in <see cref="SecureStorage"/>. Unpackaged Windows builds (and some emulators) do not
/// support SecureStorage; the password is then kept in the preferences instead (local to the app, not encrypted).
/// </summary>
public sealed class MqttSecretStore : ISecretStore
{
    private const string Key = "BrickController2.Mqtt.Password";
    private const string Section = "Mqtt";

    private readonly IPreferencesService _preferences;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="preferences">Fallback storage.</param>
    public MqttSecretStore(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <inheritdoc />
    public string? Read()
    {
        try
        {
            // SecureStorage is async only; run it on the thread pool so a UI synchronization context cannot deadlock.
            var value = Task.Run(() => SecureStorage.Default.GetAsync(Key)).GetAwaiter().GetResult();
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }
        catch (Exception)
        {
            // fall through to the preferences
        }

        return _preferences.Get(Key, string.Empty, Section) is { Length: > 0 } fallback ? fallback : null;
    }

    /// <inheritdoc />
    public void Write(string secret)
    {
        try
        {
            if (secret.Length == 0)
            {
                Task.Run(() => SecureStorage.Default.Remove(Key)).GetAwaiter().GetResult();
            }
            else
            {
                Task.Run(() => SecureStorage.Default.SetAsync(Key, secret)).GetAwaiter().GetResult();
            }

            // Remove a stale fallback copy so the old password cannot be read from the preferences.
            _preferences.Set(Key, string.Empty, Section);
        }
        catch (Exception)
        {
            _preferences.Set(Key, secret, Section);
        }
    }
}
