// The repository settings of git storage (not secret).
using BrickController2.GitStorage.GitHub;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.GitStorage.Settings;

/// <summary>
/// Repository and branch the user connected. Stored in the preferences; the login is NOT here (secret store).
/// </summary>
public sealed class GitStorageSettings
{
    private const string Section = "GitStorage";
    private const string RepositoryKey = "Repository";
    private const string BranchKey = "Branch";
    private const string DefaultBranchKey = "DefaultBranch";

    private readonly IPreferencesService _preferences;

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="preferences">Preference storage.</param>
    public GitStorageSettings(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <summary>
    /// The connected repository, or null when none is configured.
    /// </summary>
    public RepoRef? Repository
    {
        get => RepoRef.TryParse(_preferences.Get(RepositoryKey, string.Empty, Section), out var repo) ? repo : null;
        set => _preferences.Set(RepositoryKey, value?.ToString() ?? string.Empty, Section);
    }

    /// <summary>
    /// Branch typed by the user; empty means "the default branch of the repository".
    /// </summary>
    public string Branch
    {
        get => _preferences.Get(BranchKey, string.Empty, Section);
        set => _preferences.Set(BranchKey, value.Trim(), Section);
    }

    /// <summary>
    /// Default branch learned by the last connect check (empty before the first check).
    /// </summary>
    public string DefaultBranch
    {
        get => _preferences.Get(DefaultBranchKey, string.Empty, Section);
        set => _preferences.Set(DefaultBranchKey, value, Section);
    }

    /// <summary>
    /// The branch to use now: the typed one, else the known default branch, else empty (unknown yet).
    /// </summary>
    public string EffectiveBranch => Branch.Length > 0 ? Branch : DefaultBranch;

    /// <summary>
    /// Forgets repository and branch (disconnect).
    /// </summary>
    public void Clear()
    {
        Repository = null;
        Branch = string.Empty;
        DefaultBranch = string.Empty;
    }
}
