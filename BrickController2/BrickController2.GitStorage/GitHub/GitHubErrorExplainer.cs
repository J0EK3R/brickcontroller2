// The one place that turns a GitHub failure into a sentence for the user.
using System;
using BrickController2.GitStorage.Localization;

namespace BrickController2.GitStorage.GitHub;

/// <summary>
/// Maps <see cref="GitHubApiException"/> and device flow errors to translated texts. Every text passes through the
/// redactor, so a token cannot appear in a dialog even if GitHub echoes it.
/// </summary>
public sealed class GitHubErrorExplainer
{
    private readonly GitStorageTexts _texts;

    /// <summary>
    /// Creates the explainer.
    /// </summary>
    /// <param name="texts">Module texts.</param>
    public GitHubErrorExplainer(GitStorageTexts texts)
    {
        _texts = texts;
    }

    /// <summary>
    /// Text for the user.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="usesApp">True when the login is the GitHub App (changes the advice).</param>
    public string Explain(GitHubApiException exception, bool usesApp = false)
    {
        var text = exception.Failure switch
        {
            GitHubFailure.Offline => _texts.Get("No connection. Nothing was changed."),
            GitHubFailure.Unauthorized => _texts.Get(usesApp ? "The login expired. Sign in with GitHub again." : "The access token is wrong or expired. Create a new token and enter it again."),
            GitHubFailure.Forbidden => _texts.Get(usesApp
                ? "The app cannot write to this repository. Install the GitHub App on this repository (Contents: read and write)."
                : "The token cannot write to this repository. It needs the permission Contents: read and write for this repository."),
            GitHubFailure.NotFound => _texts.Get(usesApp
                ? "Repository not found or not available to the GitHub App. Install the App on this repository."
                : "Repository not found, or the token has no access to it."),
            GitHubFailure.BranchNotFound => _texts.Get("The branch does not exist in the repository."),
            GitHubFailure.RateLimited => exception.RateLimitReset is { } reset
                ? _texts.Format("GitHub rate limit reached. Try again at {0}.", reset.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture))
                : _texts.Get("GitHub rate limit reached. Try again later."),
            GitHubFailure.EmptyRepository => _texts.Get("The repository is empty."),
            GitHubFailure.HeadMoved => _texts.Get("The repository changed again and again. Nothing was written, please try again."),
            GitHubFailure.UnsupportedFormat => _texts.Get("The repository needs a newer version of this app."),
            _ => _texts.Format("GitHub error {0}: {1}", exception.StatusCode, exception.Message),
        };

        return Redactor.Redact(text);
    }
}
