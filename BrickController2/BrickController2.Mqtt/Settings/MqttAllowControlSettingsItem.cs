// Settings row "MQTT allow control": the opt-in switch of the control source.
using System;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Settings;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Switch that allows MQTT to drive the models (default off). The toggle template of the settings page has no description, so the
/// title only carries a warning sign; the explanation (anyone with access to the broker can drive the models) is in the README of
/// the MQTT module. A change restarts the session, which also republishes <c>info.features.control</c>.
/// </summary>
public sealed class MqttAllowControlSettingsItem : MqttSettingsItemBase, ISettingsToggleItem
{
    private readonly IMqttControlSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttAllowControlSettingsItem(IMqttControlSettings settings, IMqttClientService client, MqttTexts texts, Action<Action> dispatch)
        : base(client, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT allow control ⚠");

    /// <inheritdoc />
    public override int Order => 390;

    /// <inheritdoc />
    public bool IsToggled
    {
        get => _settings.AllowControl;
        set
        {
            if (_settings.AllowControl == value)
            {
                return;
            }

            _settings.AllowControl = value;
            // the value is read when a session starts: restart in the background (errors show in the status line)
            _ = Client.RestartAsync();
        }
    }
}
