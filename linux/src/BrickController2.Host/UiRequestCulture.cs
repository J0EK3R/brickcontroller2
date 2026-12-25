// UiRequestCulture: request localization options that pick the UI language per request (setting + Accept-Language).
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BrickController2.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.Net.Http.Headers;

namespace BrickController2.Host;

/// <summary>
/// Builds the <see cref="RequestLocalizationOptions"/> of the host. The standard providers (query string, cookie,
/// Accept-Language) are replaced by one provider that applies <see cref="UiLanguage.Resolve"/>: an explicit setting wins
/// over the browser, "system" follows the browser and falls back to English. The culture set here is also the one of the
/// Blazor circuit that the request opens (negotiate / connect pass through the same middleware).
/// </summary>
public static class UiRequestCulture
{
    /// <summary>
    /// Creates the options for the given live setting.
    /// </summary>
    /// <param name="setting">Holder of the configured language, read on every request.</param>
    public static RequestLocalizationOptions CreateOptions(IUiLanguageSetting setting)
    {
        var cultures = new List<CultureInfo>();
        foreach (var name in UiLanguage.Supported)
        {
            cultures.Add(CultureInfo.GetCultureInfo(name));
        }

        var options = new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(UiLanguage.English),
            SupportedCultures = cultures,
            SupportedUICultures = cultures,
        };
        options.RequestCultureProviders.Clear();
        options.RequestCultureProviders.Add(new CustomRequestCultureProvider(context => Task.FromResult<ProviderCultureResult?>(
            new ProviderCultureResult(Resolve(setting, context.Request)))));
        return options;
    }

    /// <summary>
    /// The culture name of one request.
    /// </summary>
    /// <param name="setting">Holder of the configured language.</param>
    /// <param name="request">The request (its Accept-Language header is used).</param>
    public static string Resolve(IUiLanguageSetting setting, HttpRequest request)
        => UiLanguage.Resolve(setting.Value, request.Headers[HeaderNames.AcceptLanguage].ToString());
}
