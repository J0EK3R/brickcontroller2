// Settings row "MQTT publish values": switch for the channel value messages.
using System;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Settings;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Switch that decides whether the actual output values of the channels are published (default on). The info topic
/// announces the choice when the connection is set up, so a change restarts the client.
/// </summary>
public sealed class MqttPublishValuesSettingsItem : MqttSettingsItemBase, ISettingsToggleItem
{
    private readonly IMqttValuesSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttPublishValuesSettingsItem(IMqttValuesSettings settings, IMqttClientService client, MqttTexts texts, Action<Action> dispatch)
        : base(client, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT publish values");

    /// <inheritdoc />
    public override int Order => 380;

    /// <inheritdoc />
    public bool IsToggled
    {
        get => _settings.PublishValues;
        set
        {
            if (_settings.PublishValues == value)
            {
                return;
            }

            _settings.PublishValues = value;
            // the value is read when a session starts: restart in the background (errors show in the status line)
            _ = Client.RestartAsync();
        }
    }
}
