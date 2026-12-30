// Credential storage on SecureStorage (Keychain / Keystore) with a fallback where it is unavailable.
using System;
using System.Threading.Tasks;
using BrickController2.UI.Services.Preferences;
using Microsoft.Maui.Storage;
using Newtonsoft.Json;

namespace BrickController2.GitStorage.Security;

/// <summary>
/// Keeps the credentials JSON in <see cref="SecureStorage"/>. Only where SecureStorage does not work at all (unpackaged
/// WinUI, hosts without MAUI) the bundle falls back to the preferences; <see cref="IsEncrypted"/> then reports false
/// so the settings row can say so. A copy is never kept in both places.
/// </summary>
public sealed class MauiGitSecretStore : IGitSecretStore
{
    private const string Key = "BrickController2.GitStorage.Credentials";
    private const string Section = "GitStorage";

    private readonly IPreferencesService _preferences;
    private bool _fallbackUsed;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="preferences">Fallback storage.</param>
    public MauiGitSecretStore(IPreferencesService preferences)
    {
        _preferences = preferences;
        _fallbackUsed = _preferences.Get(Key, string.Empty, Section).Length > 0;
    }

    /// <inheritdoc />
    public bool IsEncrypted => !_fallbackUsed;

    /// <inheritdoc />
    public async Task<GitCredentials?> LoadAsync()
    {
        string? json = null;
        try
        {
            // SecureStorage is async only; run it on the thread pool so a UI synchronization context cannot deadlock
            json = await Task.Run(() => SecureStorage.Default.GetAsync(Key));
        }
        catch (Exception)
        {
            // fall through to the preferences
        }

        if (string.IsNullOrEmpty(json))
        {
            json = _preferences.Get(Key, string.Empty, Section);
        }

        return string.IsNullOrEmpty(json) ? null : JsonConvert.DeserializeObject<GitCredentials>(json);
    }

    /// <inheritdoc />
    public async Task SaveAsync(GitCredentials credentials)
    {
        var json = JsonConvert.SerializeObject(credentials);
        try
        {
            await Task.Run(() => SecureStorage.Default.SetAsync(Key, json));
            _preferences.Set(Key, string.Empty, Section);
            _fallbackUsed = false;
        }
        catch (Exception)
        {
            _preferences.Set(Key, json, Section);
            _fallbackUsed = true;
        }
    }

    /// <inheritdoc />
    public async Task ClearAsync()
    {
        try
        {
            await Task.Run(() => SecureStorage.Default.Remove(Key));
        }
        catch (Exception)
        {
            // nothing to remove there
        }

        _preferences.Set(Key, string.Empty, Section);
        _fallbackUsed = false;
    }
}
