// One-line summary of the "Git storage" group on the settings page, shown below the header while the group is collapsed.
using System;
using System.ComponentModel;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Sync;
using BrickController2.UI.Services.Settings;

namespace BrickController2.GitStorage.Settings;

/// <summary>
/// Summary of the git storage group: the repository (<c>owner/name</c>) or "not configured".
/// Registered in Autofac as <see cref="ISettingsGroupSummary"/>.
/// </summary>
public sealed class GitGroupSummary : ISettingsGroupSummary
{
    private readonly GitStorageSettings _settings;
    private readonly GitSyncService _service;
    private readonly GitStorageTexts _texts;

    /// <summary>
    /// Creates the summary.
    /// </summary>
    /// <param name="settings">The git storage settings (repository).</param>
    /// <param name="service">The sync service; it reports changes of the configuration.</param>
    /// <param name="texts">Translator of the module texts.</param>
    public GitGroupSummary(GitStorageSettings settings, GitSyncService service, GitStorageTexts texts)
    {
        _settings = settings;
        _service = service;
        _texts = texts;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public string GroupId => _texts.GroupHeader;

    /// <inheritdoc />
    public string Summary => _settings.Repository?.ToString() ?? _texts.Get("Not configured");

    /// <inheritdoc />
    public void Attach() => _service.Changed += OnChanged;

    /// <inheritdoc />
    public void Detach() => _service.Changed -= OnChanged;

    // The service raises on the UI thread (like for the rows): no extra dispatch needed.
    private void OnChanged(object? sender, EventArgs e)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
}
