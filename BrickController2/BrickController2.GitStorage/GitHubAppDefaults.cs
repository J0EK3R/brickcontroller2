// Public identifiers of the GitHub App used for "Sign in with GitHub".
namespace BrickController2.GitStorage;

/// <summary>
/// The Client ID of a GitHub App is public by design (the device flow has no secret), so it is a plain constant.
/// There is no setting to override it. Never put a client secret or a private key here.
/// </summary>
public static class GitHubAppDefaults
{
    /// <summary>
    /// Client ID of the registered GitHub App (public App, installable on any GitHub account).
    /// </summary>
    public const string ClientId = "Iv23liqkYomiLB3qdq7H";

    /// <summary>
    /// URL slug of the App (<c>github.com/apps/&lt;slug&gt;</c>), used for the "install the App on this repository" hint.
    /// The slug is only used to build the install link and is never looked up at runtime
    /// (the App is public, so <c>/apps/{slug}</c> would answer, but nothing needs it).
    /// </summary>
    public const string AppSlug = "brickcontroller2-storage";

    /// <summary>
    /// Page where the App is installed on repositories.
    /// </summary>
    public static string InstallUrl => $"https://github.com/apps/{AppSlug}/installations/new";

    /// <summary>
    /// Whether "Sign in with GitHub" can be offered.
    /// </summary>
    public static bool IsConfigured => ClientId.Length > 0;
}
