// IUiLanguageSetting: read access of the web layer to the configured UI language (implemented by the host).
namespace BrickController2.Web.Services;

/// <summary>
/// The configured UI language. The value can change while the host runs (settings page); readers ask on every use.
/// </summary>
public interface IUiLanguageSetting
{
    /// <summary>
    /// <see cref="UiLanguage.Browser"/>, <see cref="UiLanguage.English"/> or <see cref="UiLanguage.German"/>.
    /// </summary>
    string Value { get; }
}
