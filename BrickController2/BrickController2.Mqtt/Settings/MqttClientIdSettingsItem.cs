// Settings row "MQTT client id": generated once, editable.
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Client id row. The id must be unique per broker (two clients with the same id kick each other out), so an empty text is rejected.
/// </summary>
public sealed class MqttClientIdSettingsItem : MqttTextSettingsItemBase
{
    private readonly IMqttSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the input dialog.</param>
    /// <param name="translationService">Translates the shared dialog words (Ok / Cancel).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttClientIdSettingsItem(IMqttSettings settings, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, dialogService, translationService, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT client id");

    /// <inheritdoc />
    public override int Order => 360;

    /// <summary>
    /// Rarely changed: shown in the collapsed "Advanced" sub-area.
    /// </summary>
    public override bool IsAdvanced => true;

    /// <inheritdoc />
    public override string Value => _settings.ClientId;

    /// <inheritdoc />
    protected override string CurrentText => _settings.ClientId;

    /// <inheritdoc />
    protected override bool IsValid(string text) => text.Trim().Length is >= 1 and <= 64;

    /// <inheritdoc />
    protected override Task StoreAsync(string text)
    {
        _settings.ClientId = text;
        return Task.CompletedTask;
    }
}
