// In-memory IPreferencesService for the camera view tests.
using System.Collections.Generic;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Preferences kept in a dictionary; like the real service an unknown key reads as the type's default.
/// </summary>
internal sealed class FakePreferences : IPreferencesService
{
    /// <summary>
    /// All stored values by "section/key".
    /// </summary>
    public Dictionary<string, object> Values { get; } = [];

    /// <inheritdoc />
    public bool ContainsKey(string key, string? section = null) => Values.ContainsKey(section + "/" + key);

    /// <inheritdoc />
    public T Get<T>(string key, string? section = null) where T : notnull =>
        Values.TryGetValue(section + "/" + key, out var value) ? (T)value : (typeof(T) == typeof(string) ? (T)(object)string.Empty : default!);

    /// <inheritdoc />
    public T Get<T>(string key, T defaultValue, string? section = null) where T : notnull =>
        Values.TryGetValue(section + "/" + key, out var value) ? (T)value : defaultValue;

    /// <inheritdoc />
    public void Set<T>(string key, T value, string? section = null) where T : notnull => Values[section + "/" + key] = value;
}
