// Settings row "MQTT user": the broker user name (empty = anonymous).
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// User name row.
/// </summary>
public sealed class MqttUserSettingsItem : MqttTextSettingsItemBase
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
    public MqttUserSettingsItem(IMqttSettings settings, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, dialogService, translationService, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT user");

    /// <inheritdoc />
    public override int Order => 330;

    /// <inheritdoc />
    public override string Value => _settings.User.Length > 0 ? _settings.User : "-";

    /// <inheritdoc />
    protected override string CurrentText => _settings.User;

    /// <inheritdoc />
    protected override Task StoreAsync(string text)
    {
        _settings.User = text;
        return Task.CompletedTask;
    }
}
