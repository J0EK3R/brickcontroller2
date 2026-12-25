// UiLanguageSetting: the mutable, thread-safe holder of the configured UI language.
namespace BrickController2.Web.Services;

/// <summary>
/// Holds the configured UI language for the process. The host creates it from settings.json and changes it when the
/// language endpoint persisted a new choice; the request localization and the pages read it on every use.
/// </summary>
public sealed class UiLanguageSetting : IUiLanguageSetting
{
    // volatile: written by a request thread, read by all others
    private volatile string _value;

    /// <summary>
    /// Creates the holder.
    /// </summary>
    /// <param name="value">Initial setting; unknown values count as <see cref="UiLanguage.Browser"/>.</param>
    public UiLanguageSetting(string? value = null)
    {
        _value = UiLanguage.Normalize(value);
    }

    /// <inheritdoc />
    public string Value => _value;

    /// <summary>
    /// Replaces the setting; the next request follows.
    /// </summary>
    /// <param name="value">New setting; unknown values count as <see cref="UiLanguage.Browser"/>.</param>
    public void Set(string? value) => _value = UiLanguage.Normalize(value);
}
