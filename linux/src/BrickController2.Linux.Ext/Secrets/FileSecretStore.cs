// FileSecretStore: keeps the MCP token and the MQTT broker password in a 0600 file of the data folder.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace BrickController2.Linux.Ext.Secrets;

/// <summary>
/// A tiny JSON key/value file (<c>secrets.json</c>) that only the service user can read (mode 0600 on Unix). It
/// replaces MAUI SecureStorage, which does not exist on this host. Access is serialized by a lock because the MCP
/// and the MQTT store share the file.
/// </summary>
public sealed class SecretFile
{
    private readonly string _path;
    private readonly object _gate = new();

    /// <summary>
    /// Creates the accessor; the file is created on the first write.
    /// </summary>
    /// <param name="dataDirectory">The data folder of the host.</param>
    public SecretFile(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "secrets.json");
    }

    /// <summary>
    /// Full path of the file (shown in tests and docs).
    /// </summary>
    public string FilePath => _path;

    /// <summary>
    /// Reads one value.
    /// </summary>
    /// <param name="key">Key of the secret.</param>
    /// <returns>The value, or null when absent or empty.</returns>
    public string? Read(string key)
    {
        lock (_gate)
        {
            return Load().TryGetValue(key, out var value) && value.Length > 0 ? value : null;
        }
    }

    /// <summary>
    /// Writes (or, for an empty text, removes) one value.
    /// </summary>
    /// <param name="key">Key of the secret.</param>
    /// <param name="value">New value.</param>
    public void Write(string key, string value)
    {
        lock (_gate)
        {
            var all = Load();
            if (value.Length == 0)
            {
                all.Remove(key);
            }
            else
            {
                all[key] = value;
            }

            Save(all);
        }
    }

    private Dictionary<string, string> Load()
    {
        if (!File.Exists(_path))
        {
            return new Dictionary<string, string>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path)) ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            // a damaged file must not block the host; the secrets are simply gone and get re-created
            return new Dictionary<string, string>();
        }
    }

    private void Save(Dictionary<string, string> all)
    {
        // write to a temp file that is already 0600, then move it over the real one: no moment with wider permissions
        var temp = _path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temp, options))
        {
            JsonSerializer.Serialize(stream, all);
        }

        File.Move(temp, _path, overwrite: true);
    }
}

/// <summary>
/// MCP token store backed by <see cref="SecretFile"/>.
/// </summary>
/// <param name="file">The shared secrets file.</param>
public sealed class McpFileSecretStore(SecretFile file) : BrickController2.McpServer.Security.ISecretStore
{
    private const string Key = "mcp.token";

    /// <inheritdoc />
    public string? Read() => file.Read(Key);

    /// <inheritdoc />
    public void Write(string secret) => file.Write(Key, secret);
}

/// <summary>
/// MQTT password store backed by <see cref="SecretFile"/>.
/// </summary>
/// <param name="file">The shared secrets file.</param>
public sealed class MqttFileSecretStore(SecretFile file) : BrickController2.Mqtt.Settings.ISecretStore
{
    private const string Key = "mqtt.password";

    /// <inheritdoc />
    public string? Read() => file.Read(Key);

    /// <inheritdoc />
    public void Write(string secret) => file.Write(Key, secret);
}
