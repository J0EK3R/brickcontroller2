// Settings row "MQTT TLS": Off / On / On (accept any certificate).
using System;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// TLS mode row. "accept any certificate" is for self-signed brokers and gives no protection against a man in the middle.
/// </summary>
public sealed class MqttTlsSettingsItem : MqttChoiceSettingsItemBase<MqttTlsMode>
{
    private readonly IMqttSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the selection dialog.</param>
    /// <param name="translationService">Translates the shared dialog words (Ok / Cancel).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttTlsSettingsItem(IMqttSettings settings, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, dialogService, translationService, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT TLS");

    /// <inheritdoc />
    public override int Order => 320;

    /// <inheritdoc />
    protected override MqttTlsMode Current
    {
        get => _settings.Tls;
        set => _settings.Tls = value;
    }

    /// <inheritdoc />
    protected override string Describe(MqttTlsMode choice) => choice switch
    {
        MqttTlsMode.On => Texts.Get("On"),
        MqttTlsMode.AcceptAnyCertificate => Texts.Get("On (accept any certificate)"),
        _ => Texts.Get("Off"),
    };
}
