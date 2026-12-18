// Settings row "MQTT Home Assistant discovery": switch for the retained discovery configs.
using System;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Settings;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Switch that decides whether Home Assistant discovery configs are published (default on). The info topic announces
/// the choice and the subscription depends on it, so a change restarts the client.
/// </summary>
public sealed class MqttDiscoverySettingsItem : MqttSettingsItemBase, ISettingsToggleItem
{
    private readonly IMqttDiscoverySettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttDiscoverySettingsItem(IMqttDiscoverySettings settings, IMqttClientService client, MqttTexts texts, Action<Action> dispatch)
        : base(client, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT Home Assistant discovery");

    /// <inheritdoc />
    public override int Order => 385;

    /// <inheritdoc />
    public bool IsToggled
    {
        get => _settings.Enabled;
        set
        {
            if (_settings.Enabled == value)
            {
                return;
            }

            _settings.Enabled = value;
            // the value is read when a session starts: restart in the background (errors show in the status line)
            _ = Client.RestartAsync();
        }
    }
}
