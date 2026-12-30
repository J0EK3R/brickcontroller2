// Settings row "MQTT discovery prefix": validated, default "homeassistant".
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.Mqtt.Publishing;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Discovery prefix row. An empty text restores the default prefix.
/// </summary>
public sealed class MqttDiscoveryPrefixSettingsItem : MqttTextSettingsItemBase
{
    private readonly IMqttDiscoverySettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the input dialog.</param>
    /// <param name="translationService">Translates the shared dialog words (Ok / Cancel).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttDiscoveryPrefixSettingsItem(IMqttDiscoverySettings settings, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, dialogService, translationService, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT discovery prefix");

    /// <inheritdoc />
    public override int Order => 386;

    /// <summary>
    /// Rarely changed: shown in the collapsed "Advanced" sub-area.
    /// </summary>
    public override bool IsAdvanced => true;

    /// <summary>
    /// The prefix only matters while the Home Assistant discovery is on.
    /// </summary>
    public override bool IsVisible => base.IsVisible && _settings.Enabled;

    /// <inheritdoc />
    public override string Value => _settings.Prefix;

    /// <inheritdoc />
    protected override string CurrentText => _settings.Prefix;

    /// <inheritdoc />
    protected override bool IsValid(string text) => text.Trim().Length == 0 || MqttTopics.IsValidPrefix(text);

    /// <inheritdoc />
    protected override Task StoreAsync(string text)
    {
        _settings.Prefix = text;
        return Task.CompletedTask;
    }
}
