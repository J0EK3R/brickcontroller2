// JsonPreferencesService: file based replacement for the MAUI Preferences used by the core.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Linux.Platform;

/// <summary>
/// Stores preferences (bool, int, float, string and enums as string) as one JSON document, written atomically.
/// Semantics follow the MAUI implementation: a missing key yields the type default (enums throw like before).
/// </summary>
public sealed class JsonPreferencesService : IPreferencesService
{
    private readonly object _lock = new();
    private readonly string _path;
    private readonly Dictionary<string, JsonElement> _values;

    /// <summary>
    /// Creates the service and loads the file if it exists. A corrupt file is moved aside and ignored.
    /// </summary>
    /// <param name="path">Full path of the preferences file.</param>
    public JsonPreferencesService(string path)
    {
        _path = path;
        _values = Load(path);
    }

    /// <inheritdoc />
    public bool ContainsKey(string key, string? section = null)
    {
        lock (_lock)
        {
            return _values.ContainsKey(Compose(key, section));
        }
    }

    /// <inheritdoc />
    public T Get<T>(string key, string? section = null) where T : notnull
    {
        lock (_lock)
        {
            _values.TryGetValue(Compose(key, section), out var element);
            var present = element.ValueKind != JsonValueKind.Undefined;

            if (typeof(T).IsEnum)
            {
                var text = present ? element.GetString() ?? string.Empty : string.Empty;
                return (T)Enum.Parse(typeof(T), text);
            }

            object result = Type.GetTypeCode(typeof(T)) switch
            {
                TypeCode.Boolean => present && element.GetBoolean(),
                TypeCode.Int32 => present ? element.GetInt32() : 0,
                TypeCode.Single => present ? element.GetSingle() : 0F,
                TypeCode.String => present ? element.GetString() ?? string.Empty : string.Empty,
                _ => throw new NotSupportedException($"{typeof(T)} is not supported."),
            };
            return (T)result;
        }
    }

    /// <inheritdoc />
    public T Get<T>(string key, T defaultValue, string? section = null) where T : notnull
    {
        lock (_lock)
        {
            return ContainsKey(key, section) ? Get<T>(key, section) : defaultValue;
        }
    }

    /// <inheritdoc />
    public void Set<T>(string key, T value, string? section = null) where T : notnull
    {
        lock (_lock)
        {
            object stored = typeof(T).IsEnum
                ? value.ToString()!
                : value switch
                {
                    bool or int or float or string => value,
                    _ => throw new NotSupportedException($"{typeof(T)} is not supported."),
                };

            _values[Compose(key, section)] = JsonSerializer.SerializeToElement(stored);
            Save();
        }
    }

    /// <summary>
    /// Builds the dictionary key; section and key are separated by a character that cannot occur in a name.
    /// </summary>
    private static string Compose(string key, string? section) => (section ?? string.Empty) + "\u001f" + key;

    /// <summary>
    /// Loads the file; on any problem the file is renamed to *.corrupt and an empty set is returned.
    /// </summary>
    private static Dictionary<string, JsonElement> Load(string path)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, JsonElement>();
        }

        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(stream) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            File.Move(path, path + ".corrupt", overwrite: true);
            return new Dictionary<string, JsonElement>();
        }
    }

    /// <summary>
    /// Writes the document to a temporary file and renames it over the real one (atomic on POSIX).
    /// </summary>
    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_values, new JsonSerializerOptions { WriteIndented = true }), System.Text.Encoding.UTF8);
        File.Move(temp, _path, overwrite: true);
    }
}
