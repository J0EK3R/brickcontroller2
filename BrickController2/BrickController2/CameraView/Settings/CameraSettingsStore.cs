// Preferences-backed implementation of ICameraSettingsStore.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// Keeps the camera panel state in the app preferences, section "Camera". Lists are stored as JSON; unreadable
/// JSON counts as empty so a damaged value can never stop the app.
/// </summary>
public sealed class CameraSettingsStore : ICameraSettingsStore
{
    internal const string Section = "Camera";
    internal const string KeyEnabled = "Enabled";
    internal const string KeyOpen = "PanelOpen";
    internal const string KeySize = "PanelSize";
    internal const string KeyCameras = "Cameras";
    internal const string KeyGlobalSelection = "Selection";
    internal const string KeySelectionPrefix = "Selection.";
    internal const string KeySelectionIndex = "SelectionCreations";
    internal const string KeyImportBase = "ImportBaseUrl";

    /// <summary>
    /// Smallest and largest stored panel size.
    /// </summary>
    internal const float MinSize = 0.2f;
    internal const float MaxSize = 0.7f;
    internal const float DefaultSize = 0.4f;

    private readonly IPreferencesService _preferences;
    private readonly object _lock = new();
    private IReadOnlyList<CameraEntry>? _cameras;

    /// <summary>
    /// Creates the store.
    /// </summary>
    public CameraSettingsStore(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool Enabled
    {
        get => _preferences.Get(KeyEnabled, true, Section);
        set => SetValue(KeyEnabled, value, Enabled);
    }

    /// <inheritdoc />
    public bool PanelOpen
    {
        get => _preferences.Get(KeyOpen, false, Section);
        set => SetValue(KeyOpen, value, PanelOpen);
    }

    /// <inheritdoc />
    public float PanelSize
    {
        get => Math.Clamp(_preferences.Get(KeySize, DefaultSize, Section), MinSize, MaxSize);
        set => SetValue(KeySize, Math.Clamp(value, MinSize, MaxSize), PanelSize);
    }

    /// <inheritdoc />
    public string LastImportBaseUrl
    {
        get => _preferences.Get(KeyImportBase, string.Empty, Section);
        set => _preferences.Set(KeyImportBase, value, Section);
    }

    /// <inheritdoc />
    public IReadOnlyList<CameraEntry> Cameras
    {
        get
        {
            lock (_lock)
            {
                return _cameras ??= ReadCameras();
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CameraEntry> EnabledCameras => Cameras.Where(c => c.Enabled).ToList();

    /// <inheritdoc />
    public void SaveCameras(IEnumerable<CameraEntry> cameras)
    {
        var list = cameras.ToList();
        lock (_lock)
        {
            _cameras = list;
            _preferences.Set(KeyCameras, JsonSerializer.Serialize(list), Section);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSelection(int? creationId)
    {
        var key = creationId is { } id ? KeySelectionPrefix + id : KeyGlobalSelection;
        var stored = ReadIds(key);
        if (stored is null && creationId is not null)
        {
            // A creation without a choice of its own shows what was chosen last elsewhere.
            stored = ReadIds(KeyGlobalSelection);
        }

        var known = Cameras.Select(c => c.Id).ToHashSet();
        return (stored ?? []).Where(known.Contains).ToList();
    }

    /// <inheritdoc />
    public void SetSelection(int? creationId, IEnumerable<string> cameraIds)
    {
        var json = JsonSerializer.Serialize(cameraIds.Distinct().ToList());
        if (creationId is { } id)
        {
            _preferences.Set(KeySelectionPrefix + id, json, Section);
            var index = ReadIndex();
            if (index.Add(id))
            {
                _preferences.Set(KeySelectionIndex, JsonSerializer.Serialize(index.OrderBy(i => i)), Section);
            }
        }
        else
        {
            _preferences.Set(KeyGlobalSelection, json, Section);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void PruneSelections(IEnumerable<int> existingCreationIds)
    {
        var existing = existingCreationIds.ToHashSet();
        var index = ReadIndex();
        var orphans = index.Where(id => !existing.Contains(id)).ToList();
        if (orphans.Count == 0)
        {
            return;
        }

        foreach (var id in orphans)
        {
            // Preferences cannot remove a key through the service; an empty value is read as "no choice".
            _preferences.Set(KeySelectionPrefix + id, string.Empty, Section);
            index.Remove(id);
        }

        _preferences.Set(KeySelectionIndex, JsonSerializer.Serialize(index.OrderBy(i => i)), Section);
    }

    private void SetValue<T>(string key, T value, T current) where T : notnull
    {
        if (EqualityComparer<T>.Default.Equals(value, current))
        {
            return;
        }

        _preferences.Set(key, value, Section);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private IReadOnlyList<CameraEntry> ReadCameras()
    {
        try
        {
            var json = _preferences.Get(KeyCameras, string.Empty, Section);
            var list = json.Length == 0 ? null : JsonSerializer.Deserialize<List<CameraEntry>>(json);
            // Entries without id or with an unusable URL cannot be shown or selected.
            return (list ?? []).Where(c => !string.IsNullOrEmpty(c?.Id) && CameraEntry.IsValidUrl(c.Url)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Stored ids of a selection key, null when no choice was stored (or the value is unreadable).
    /// </summary>
    private List<string>? ReadIds(string key)
    {
        var json = _preferences.Get(key, string.Empty, Section);
        if (json.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private HashSet<int> ReadIndex()
    {
        var json = _preferences.Get(KeySelectionIndex, string.Empty, Section);
        try
        {
            return json.Length == 0 ? [] : JsonSerializer.Deserialize<HashSet<int>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
