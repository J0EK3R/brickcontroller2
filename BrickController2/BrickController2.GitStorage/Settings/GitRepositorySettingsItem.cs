// Settings rows "Repository" and "Branch": which repository and branch hold the data.
using System;
using System.Threading.Tasks;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Sync;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.GitStorage.Settings;

/// <summary>
/// Row "Repository": value <c>owner/repo</c>; a pasted GitHub URL is accepted and shortened.
/// </summary>
public sealed class GitRepositorySettingsItem : GitSettingsItemBase
{
    private readonly GitStorageSettings _settings;
    private readonly GitSyncService _service;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _coreTexts;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">Repository settings.</param>
    /// <param name="service">Sync service.</param>
    /// <param name="dialogs">Dialogs.</param>
    /// <param name="coreTexts">Core translations (Ok, Cancel).</param>
    /// <param name="texts">Module texts.</param>
    public GitRepositorySettingsItem(GitStorageSettings settings, GitSyncService service, IDialogService dialogs, ITranslationService coreTexts, GitStorageTexts texts)
        : base(service, texts)
    {
        _settings = settings;
        _service = service;
        _dialogs = dialogs;
        _coreTexts = coreTexts;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("Repository");

    /// <inheritdoc />
    public override int Order => 200;

    /// <inheritdoc />
    public override string Value => _settings.Repository is { } repo ? Shorten(repo.Name) : Texts.Get("None");

    /// <inheritdoc />
    public override string Status => _settings.Repository?.ToString() ?? Texts.Get("Not connected");

    /// <inheritdoc />
    protected override Task OnPressedAsync() => RunSafeAsync(async () =>
    {
        var result = await _dialogs.ShowInputDialogAsync(
            _settings.Repository?.ToString() ?? string.Empty,
            Texts.Get("GitHub repository (owner/name)"),
            _coreTexts.Translate("Ok"),
            _coreTexts.Translate("Cancel"),
            KeyboardType.Text,
            text => text.Trim().Length == 0 || RepoRef.TryParse(text, out _),
            DisappearingToken);

        if (!result.IsOk)
        {
            return;
        }

        // a different repository starts without a remembered default branch
        _settings.Repository = RepoRef.TryParse(result.Result, out var repo) ? repo : null;
        _settings.DefaultBranch = string.Empty;
        await _service.ConfigurationChangedAsync();
        RaiseChanged();
    });
}

/// <summary>
/// Row "Branch": empty means the default branch of the repository.
/// </summary>
public sealed class GitBranchSettingsItem : GitSettingsItemBase
{
    private readonly GitStorageSettings _settings;
    private readonly GitSyncService _service;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _coreTexts;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">Repository settings.</param>
    /// <param name="service">Sync service.</param>
    /// <param name="dialogs">Dialogs.</param>
    /// <param name="coreTexts">Core translations (Ok, Cancel).</param>
    /// <param name="texts">Module texts.</param>
    public GitBranchSettingsItem(GitStorageSettings settings, GitSyncService service, IDialogService dialogs, ITranslationService coreTexts, GitStorageTexts texts)
        : base(service, texts)
    {
        _settings = settings;
        _service = service;
        _dialogs = dialogs;
        _coreTexts = coreTexts;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("Branch");

    /// <inheritdoc />
    public override int Order => 201;

    /// <summary>
    /// The branch is rarely changed (the default branch is used): shown in the collapsed "Advanced" sub-area.
    /// </summary>
    public override bool IsAdvanced => true;

    /// <summary>
    /// A branch only makes sense once a repository is set.
    /// </summary>
    public override bool IsVisible => _settings.Repository is not null;

    /// <inheritdoc />
    public override string Value => _settings.Branch.Length > 0 ? Shorten(_settings.Branch) : Texts.Get("default");

    /// <inheritdoc />
    public override string Status => _settings.Branch.Length > 0
        ? _settings.Branch
        : _settings.DefaultBranch.Length > 0 ? Texts.Format("default ({0})", _settings.DefaultBranch) : string.Empty;

    /// <inheritdoc />
    protected override Task OnPressedAsync() => RunSafeAsync(async () =>
    {
        var result = await _dialogs.ShowInputDialogAsync(
            _settings.Branch,
            Texts.Get("Branch (empty = default)"),
            _coreTexts.Translate("Ok"),
            _coreTexts.Translate("Cancel"),
            KeyboardType.Text,
            text => IsValidBranch(text.Trim()),
            DisappearingToken);

        if (result.IsOk)
        {
            _settings.Branch = result.Result;
            await _service.ConfigurationChangedAsync();
            RaiseChanged();
        }
    });

    /// <summary>
    /// A branch name is empty (default) or free of characters git refuses.
    /// </summary>
    /// <param name="text">Typed text.</param>
    internal static bool IsValidBranch(string text)
        => text.Length == 0 || (text.Length <= 200 && !text.StartsWith('/') && !text.EndsWith('/') && !text.Contains("..", StringComparison.Ordinal)
                                && text.IndexOfAny(new[] { ' ', '~', '^', ':', '?', '*', '[', '\\' }) < 0);
}
