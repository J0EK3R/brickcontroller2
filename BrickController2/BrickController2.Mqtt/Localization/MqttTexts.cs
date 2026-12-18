// Translator of the MQTT module: texts come from the module-owned MqttResources (.resx), not from the core resources.
using System;
using System.Globalization;
using System.Resources;
using BrickController2.Mqtt.Connection;
using BrickController2.PlatformServices.Localization;

namespace BrickController2.Mqtt.Localization;

/// <summary>
/// Looks up the texts of the MQTT settings rows in the module's own resource files (neutral = English, <c>.de</c> = German).
/// Languages without a satellite file (e.g. Hungarian) fall back to English; an unknown key degrades to the key itself,
/// which by convention is the English text.
/// </summary>
public sealed class MqttTexts
{
    // Base name = root namespace + folder + file name (default manifest name of the SDK).
    internal const string ResourceBaseName = "BrickController2.Mqtt.Resources.MqttResources";

    private static readonly ResourceManager _resourceManager = new(ResourceBaseName, typeof(MqttTexts).Assembly);

    private readonly Func<CultureInfo> _culture;

    /// <summary>
    /// Creates the translator for the app language.
    /// </summary>
    /// <param name="localizationService">Provides the current UI culture.</param>
    public MqttTexts(ILocalizationService localizationService)
        : this(() => localizationService.CurrentCultureInfo)
    {
    }

    /// <summary>
    /// Creates the translator for a given culture source (tests).
    /// </summary>
    /// <param name="culture">Returns the culture to translate to, evaluated on every lookup.</param>
    internal MqttTexts(Func<CultureInfo> culture)
    {
        _culture = culture;
    }

    /// <summary>
    /// Header text and group id of all MQTT rows (the same string for every row, so the page groups them).
    /// </summary>
    public string GroupHeader => Get("GroupHeader");

    /// <summary>
    /// Returns the translated text of a key; never throws.
    /// </summary>
    /// <param name="key">Resource key (the English text or a short id).</param>
    /// <returns>The translated text, the English text if the language has none, or the key itself if it is unknown.</returns>
    public string Get(string key) => _resourceManager.GetString(key, _culture()) ?? key;

    /// <summary>
    /// Returns a translated text with its placeholders filled.
    /// </summary>
    /// <param name="key">Resource key of a format string.</param>
    /// <param name="args">Format arguments.</param>
    public string Format(string key, params object[] args) => string.Format(_culture(), Get(key), args);

    /// <summary>
    /// Translated status line of the broker row (the model's <see cref="MqttStatus.Text"/> stays English for logs and tests).
    /// </summary>
    /// <param name="status">The connection status.</param>
    public string StatusText(MqttStatus status) => status.State switch
    {
        MqttState.Connected => Get("Connected"),
        MqttState.Connecting => Get("Connecting..."),
        MqttState.Reconnecting => status.Error is null ? Get("Reconnecting...") : Format("Reconnecting... ({0})", status.Error),
        MqttState.Error => Format("Error: {0}", status.Error ?? string.Empty),
        _ => string.Empty,
    };
}
