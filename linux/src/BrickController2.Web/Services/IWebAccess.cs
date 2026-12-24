// IWebAccess: read access of the pages to the web login state (implemented by the host, changed through /settings/access).
namespace BrickController2.Web.Services;

/// <summary>
/// Whether the web UI currently asks for the access token. The value can change while the host runs (settings page), the
/// pages read it when they are rendered.
/// </summary>
public interface IWebAccess
{
    /// <summary>
    /// True when a login with the access token is required.
    /// </summary>
    bool Required { get; }

    /// <summary>
    /// The access token, shown on the settings page to a logged in browser.
    /// </summary>
    string Token { get; }

    /// <summary>
    /// True when the token comes from the BC2_TOKEN environment variable (it cannot be regenerated then).
    /// </summary>
    bool TokenFromEnvironment { get; }
}
