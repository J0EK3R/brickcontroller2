// Translator of the git storage module: texts come from the module-owned resources, not from the core resources.
using System;
using System.Globalization;
using System.Resources;
using BrickController2.PlatformServices.Localization;

namespace BrickController2.GitStorage.Localization;

/// <summary>
/// Looks up the texts of git storage in its own resource files (neutral = English, <c>.de</c> = German,
/// <c>.hu</c> = Hungarian). A language without a satellite file falls back to English; an unknown key degrades to the
/// key itself, which by convention is the English text.
/// </summary>
public sealed class GitStorageTexts
{
    internal const string ResourceBaseName = "BrickController2.GitStorage.Resources.GitStorageResources";

    private static readonly ResourceManager _resourceManager = new(ResourceBaseName, typeof(GitStorageTexts).Assembly);

    private readonly Func<CultureInfo> _culture;

    /// <summary>
    /// Creates the translator for the app language.
    /// </summary>
    /// <param name="localizationService">Provides the current UI culture.</param>
    public GitStorageTexts(ILocalizationService localizationService)
        : this(() => localizationService.CurrentCultureInfo)
    {
    }

    /// <summary>
    /// Creates the translator for a given culture source (tests).
    /// </summary>
    /// <param name="culture">Returns the culture to translate to, evaluated on every lookup.</param>
    internal GitStorageTexts(Func<CultureInfo> culture)
    {
        _culture = culture;
    }

    /// <summary>
    /// Header text and group id of all git storage rows.
    /// </summary>
    public string GroupHeader => Get("Git storage");

    /// <summary>
    /// Returns the translated text of a key; never throws.
    /// </summary>
    /// <param name="key">Resource key (the English text).</param>
    public string Get(string key) => _resourceManager.GetString(key, _culture()) ?? key;

    /// <summary>
    /// Returns a translated text with its placeholders filled.
    /// </summary>
    /// <param name="key">Resource key of a format string.</param>
    /// <param name="args">Format arguments.</param>
    public string Format(string key, params object[] args) => string.Format(_culture(), Get(key), args);
}
