// Settings rows "Check connection" and "Repository browser".
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Sync;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;
using BrickController2.UI.ViewModels;

namespace BrickController2.GitStorage.Settings;

/// <summary>
/// Row "Check connection": reads the repository and tells what the settings mean (found, branch, private/public, writable).
/// </summary>
public sealed class GitCheckSettingsItem : GitSettingsItemBase
{
    private readonly GitStorageSettings _settings;
    private readonly IGitHubClient _github;
    private readonly GitTokenProvider _tokens;
    private readonly GitSyncService _service;
    private readonly GitHubErrorExplainer _explainer;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _coreTexts;
    private string _status = string.Empty;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">Repository settings.</param>
    /// <param name="github">GitHub access.</param>
    /// <param name="tokens">Credentials.</param>
    /// <param name="service">Sync service.</param>
    /// <param name="explainer">Error texts.</param>
    /// <param name="dialogs">Dialogs.</param>
    /// <param name="coreTexts">Core translations.</param>
    /// <param name="texts">Module texts.</param>
    public GitCheckSettingsItem(
        GitStorageSettings settings,
        IGitHubClient github,
        GitTokenProvider tokens,
        GitSyncService service,
        GitHubErrorExplainer explainer,
        IDialogService dialogs,
        ITranslationService coreTexts,
        GitStorageTexts texts)
        : base(service, texts)
    {
        _settings = settings;
        _github = github;
        _tokens = tokens;
        _service = service;
        _explainer = explainer;
        _dialogs = dialogs;
        _coreTexts = coreTexts;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("Check connection");

    /// <inheritdoc />
    public override int Order => 203;

    /// <summary>
    /// A diagnostic action that is rarely needed: shown in the collapsed "Advanced" sub-area.
    /// </summary>
    public override bool IsAdvanced => true;

    /// <summary>
    /// There is nothing to check before a repository is set.
    /// </summary>
    public override bool IsVisible => _settings.Repository is not null;

    /// <inheritdoc />
    public override string Value => Texts.Get("Check");

    /// <inheritdoc />
    public override string Status => _status;

    /// <inheritdoc />
    protected override Task OnPressedAsync() => RunSafeAsync(async () =>
    {
        var repo = _settings.Repository;
        if (repo is null)
        {
            await Show(Texts.Get("Enter the repository in the settings first."));
            return;
        }

        string text;
        try
        {
            text = await CheckAsync(repo);
        }
        catch (GitHubApiException exception)
        {
            text = _explainer.Explain(exception, (await _tokens.GetCredentialsAsync())?.Kind == GitLoginKind.GitHubApp);
        }

        _status = text.Split('\n')[0];
        RaiseChanged();
        await Show(text);
    });

    // Builds the report; one line per finding, warnings last.
    private async Task<string> CheckAsync(RepoRef repo)
    {
        var credentials = await _tokens.GetCredentialsAsync();
        if (credentials is null)
        {
            return Texts.Get("Not signed in. Use the Login row first.");
        }

        var info = await _github.GetRepositoryAsync(repo, DisappearingToken);
        if (info.IsArchived)
        {
            return Texts.Format("{0} is archived and read-only.", repo);
        }

        var branch = _settings.Branch.Length > 0 ? _settings.Branch : info.DefaultBranch;
        _settings.DefaultBranch = info.DefaultBranch;
        var snapshot = await _github.GetSnapshotAsync(repo, branch, DisappearingToken);
        await _service.ConfigurationChangedAsync();

        var lines = new List<string>
        {
            Texts.Format("Repository found: {0} ({1})", repo, info.IsPrivate ? Texts.Get("private") : Texts.Get("public")),
            Texts.Format("Branch: {0}", branch),
            info.CanPush switch
            {
                true => Texts.Get("Writable: yes"),
                false => Texts.Get("Writable: no, the login cannot write here"),
                null => Texts.Get("Writable: not known, it is checked on the first upload"),
            },
            snapshot is null
                ? Texts.Get("The repository is empty; the first upload creates bc2/bc2.json.")
                : Texts.Format("Items in the repository: {0}", snapshot.Files.Keys.Count(IsItem)),
        };

        if (!info.IsPrivate)
        {
            lines.Add(Texts.Get("Warning: this repository is public. Everyone can read your creations, including device addresses."));
        }

        if (credentials.IsClassicToken)
        {
            lines.Add(Texts.Get("Warning: a classic token can do far more than needed. A fine-grained token for this repository only is safer."));
        }

        return string.Join("\n", lines);
    }

    private static bool IsItem(string path) => Layout.RepoLayout.TryParseItemPath(path, out _, out _);

    private Task Show(string text) => _dialogs.ShowMessageBoxAsync(Texts.GroupHeader, text, _coreTexts.Translate("Ok"), DisappearingToken);
}

/// <summary>
/// Row "Repository browser": opens the page that lists the repository content.
/// </summary>
public sealed class GitBrowserSettingsItem : GitSettingsItemBase
{
    private readonly INavigationService _navigation;
    private readonly GitStorageSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="service">Sync service.</param>
    /// <param name="navigation">Navigation to the browser page.</param>
    /// <param name="texts">Module texts.</param>
    public GitBrowserSettingsItem(GitStorageSettings settings, GitSyncService service, INavigationService navigation, GitStorageTexts texts)
        : base(service, texts)
    {
        _settings = settings;
        _navigation = navigation;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("Repository browser");

    /// <inheritdoc />
    public override int Order => 204;

    /// <summary>
    /// There is nothing to browse before a repository is set.
    /// </summary>
    public override bool IsVisible => _settings.Repository is not null;

    /// <inheritdoc />
    public override string Value => Texts.Get("Open");

    /// <inheritdoc />
    protected override Task OnPressedAsync() => _navigation.NavigateToAsync<RepositoryBrowserPageViewModel>();
}
