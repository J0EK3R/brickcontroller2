// HostLocalization: culture handling and translations of the host without MAUI Essentials.
using System.Globalization;
using BrickController2.Helpers;
using BrickController2.PlatformServices.Localization;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Linux.Platform;

/// <summary>
/// The culture the core translates with. A web host serves several browsers, so the culture is the one of the running
/// request or Blazor circuit (<see cref="CultureInfo.CurrentUICulture"/>, set by the request localization). Code without
/// a request (MCP, MQTT, background jobs) gets the process default, which the host sets to the explicit UI language
/// choice (English when the language follows the browser).
/// </summary>
public sealed class HostLocalizationService : ILocalizationService
{
    /// <inheritdoc />
    public CultureInfo CurrentCultureInfo
    {
        get => CultureInfo.CurrentUICulture;
        // the process default: threads that have no culture of their own (background work) follow it
        set => CultureInfo.DefaultThreadCurrentUICulture = value;
    }

    /// <inheritdoc />
    public CultureInfo DefaultCultureInfo => CultureInfo.GetCultureInfo("en");
}

/// <summary>
/// <see cref="ITranslationService"/> that reads the core resource file directly. The core's own
/// <c>TranslationService</c> looks the localization service up through the MAUI application and cannot be used here.
/// </summary>
public sealed class HostTranslationService : ITranslationService
{
    private readonly ILocalizationService _localization;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="localization">Provides the culture to translate with.</param>
    public HostTranslationService(ILocalizationService localization)
    {
        _localization = localization;
    }

    /// <inheritdoc />
    public string Translate(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        // unknown keys come back unchanged, like in the app
        return ResourceHelper.TranslationResourceManager.GetString(key, _localization.CurrentCultureInfo) ?? key;
    }
}
