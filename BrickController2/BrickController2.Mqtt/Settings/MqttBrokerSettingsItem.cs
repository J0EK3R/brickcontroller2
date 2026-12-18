// Settings row "MQTT broker": host[:port] or ws(s)://host[:port]/path, plus the connection status line.
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Shows the broker address and the connection status (connected, reconnecting, error text).
/// </summary>
public sealed class MqttBrokerSettingsItem : MqttTextSettingsItemBase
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
    public MqttBrokerSettingsItem(IMqttSettings settings, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, dialogService, translationService, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT broker");

    /// <inheritdoc />
    public override int Order => 310;

    /// <inheritdoc />
    public override string Value => _settings.Broker.Length > 0 ? _settings.Broker : "-";

    /// <inheritdoc />
    public override string Status => Texts.StatusText(Client.Status);

    /// <inheritdoc />
    protected override string CurrentText => _settings.Broker;

    /// <inheritdoc />
    protected override bool IsValid(string text)
        => text.Trim().Length == 0 || MqttBrokerAddress.TryParse(text, false, out _);

    /// <inheritdoc />
    protected override Task StoreAsync(string text)
    {
        _settings.Broker = text;
        return Task.CompletedTask;
    }
}
