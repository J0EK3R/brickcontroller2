// Local memory of what was synced: which item belongs to which file and what its content hash was.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BrickController2.GitStorage.Settings;
using Newtonsoft.Json;

namespace BrickController2.GitStorage.Sync;

/// <summary>
/// Link of a local item to a repository file.
/// </summary>
/// <param name="Path">Full path of the file.</param>
/// <param name="BaseSha">Blob hash at the last sync.</param>
/// <param name="SyncedAt">When the last sync happened.</param>
public sealed record LinkEntry(string Path, string BaseSha, DateTimeOffset SyncedAt);

/// <summary>
/// Persistent links, kept in a JSON file in the app data folder (not in the database, so there is no schema change and
/// nothing leaks into exports). One set of links per <c>owner/repo@branch</c>, so switching the repository never mixes
/// states. The file contains no secret.
/// </summary>
public sealed class SyncStateStore
{
    private const string FileName = "git-storage-state.json";

    private readonly object _gate = new();
    private readonly string _file;
    private Dictionary<string, Dictionary<string, LinkEntry>>? _data;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="environment">Gives the data folder.</param>
    public SyncStateStore(IGitStorageEnvironment environment)
    {
        _file = Path.Combine(environment.DataDirectory, FileName);
    }

    /// <summary>
    /// The link of an item, or null.
    /// </summary>
    /// <param name="repoKey">Repository key.</param>
    /// <param name="itemKey">Item key (<see cref="Layout.ItemKinds.LinkKey"/>).</param>
    public LinkEntry? Get(string repoKey, string itemKey)
    {
        lock (_gate)
        {
            return Load().TryGetValue(repoKey, out var items) && items.TryGetValue(itemKey, out var entry) ? entry : null;
        }
    }

    /// <summary>
    /// All links of a repository (item key to link).
    /// </summary>
    /// <param name="repoKey">Repository key.</param>
    public IReadOnlyDictionary<string, LinkEntry> All(string repoKey)
    {
        lock (_gate)
        {
            return Load().TryGetValue(repoKey, out var items) ? new Dictionary<string, LinkEntry>(items) : new Dictionary<string, LinkEntry>();
        }
    }

    /// <summary>
    /// Creates or replaces a link.
    /// </summary>
    /// <param name="repoKey">Repository key.</param>
    /// <param name="itemKey">Item key.</param>
    /// <param name="entry">The link.</param>
    public void Set(string repoKey, string itemKey, LinkEntry entry)
    {
        lock (_gate)
        {
            var data = Load();
            if (!data.TryGetValue(repoKey, out var items))
            {
                data[repoKey] = items = new Dictionary<string, LinkEntry>();
            }

            items[itemKey] = entry;
            Save();
        }
    }

    /// <summary>
    /// Removes a link (the item becomes "not linked").
    /// </summary>
    /// <param name="repoKey">Repository key.</param>
    /// <param name="itemKey">Item key.</param>
    public void Remove(string repoKey, string itemKey)
    {
        lock (_gate)
        {
            if (Load().TryGetValue(repoKey, out var items) && items.Remove(itemKey))
            {
                Save();
            }
        }
    }

    /// <summary>
    /// The item key linked to a path, or null.
    /// </summary>
    /// <param name="repoKey">Repository key.</param>
    /// <param name="path">Full path.</param>
    public string? FindItemByPath(string repoKey, string path)
        => All(repoKey).FirstOrDefault(pair => string.Equals(pair.Value.Path, path, StringComparison.Ordinal)).Key;

    // Lazy load; a damaged file is treated as empty (links can be re-created by the browser).
    private Dictionary<string, Dictionary<string, LinkEntry>> Load()
    {
        if (_data is not null)
        {
            return _data;
        }

        try
        {
            _data = File.Exists(_file)
                ? JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, LinkEntry>>>(File.ReadAllText(_file))
                : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            _data = null;
        }

        return _data ??= new Dictionary<string, Dictionary<string, LinkEntry>>();
    }

    // Writes through a temp file so a crash cannot leave half a file.
    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(_data, Formatting.Indented));
        File.Move(temp, _file, overwrite: true);
    }
}
