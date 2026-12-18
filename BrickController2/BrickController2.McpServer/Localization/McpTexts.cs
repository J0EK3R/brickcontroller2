// Translator of the MCP module: texts come from the module-owned McpResources (.resx), not from the core resources.
using System;
using System.Globalization;
using System.Resources;
using BrickController2.PlatformServices.Localization;

namespace BrickController2.McpServer.Localization;

/// <summary>
/// Looks up the texts of the MCP settings rows in the module's own resource files (neutral = English, <c>.de</c> = German).
/// Languages without a satellite file (e.g. Hungarian) fall back to English; an unknown key degrades to the key itself,
/// which by convention is the English text.
/// </summary>
public sealed class McpTexts
{
    // Base name = root namespace + folder + file name (default manifest name of the SDK).
    internal const string ResourceBaseName = "BrickController2.McpServer.Resources.McpResources";

    private static readonly ResourceManager _resourceManager = new(ResourceBaseName, typeof(McpTexts).Assembly);

    private readonly Func<CultureInfo> _culture;

    /// <summary>
    /// Creates the translator for the app language.
    /// </summary>
    /// <param name="localizationService">Provides the current UI culture.</param>
    public McpTexts(ILocalizationService localizationService)
        : this(() => localizationService.CurrentCultureInfo)
    {
    }

    /// <summary>
    /// Creates the translator for a given culture source (tests).
    /// </summary>
    /// <param name="culture">Returns the culture to translate to, evaluated on every lookup.</param>
    internal McpTexts(Func<CultureInfo> culture)
    {
        _culture = culture;
    }

    /// <summary>
    /// Header text and group id of all MCP rows (the same string for every row, so the page groups them).
    /// </summary>
    public string GroupHeader => Get("GroupHeader");

    /// <summary>
    /// Returns the translated text of a key; never throws.
    /// </summary>
    /// <param name="key">Resource key (English text or a short id).</param>
    /// <returns>The translated text, the English text if the language has none, or the key itself if it is unknown.</returns>
    public string Get(string key) => _resourceManager.GetString(key, _culture()) ?? key;

    /// <summary>
    /// Returns a translated text with its placeholders filled.
    /// </summary>
    /// <param name="key">Resource key of a format string.</param>
    /// <param name="args">Format arguments.</param>
    public string Format(string key, params object[] args) => string.Format(_culture(), Get(key), args);
}
