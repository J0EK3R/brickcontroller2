// Settings row "MQTT": the on/off switch.
using System;
using BrickController2.Mqtt.Connection;
using BrickController2.UI.Services.Settings;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Switch that enables the MQTT client (default off). Toggling starts or stops the connection; the connection status is
/// shown in the status line of the broker row.
/// </summary>
public sealed class MqttEnabledSettingsItem : MqttSettingsItemBase, ISettingsToggleItem
{
    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="client">The client service.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttEnabledSettingsItem(IMqttClientService client, Action<Action> dispatch)
        : base(client, dispatch)
    {
    }

    /// <inheritdoc />
    public override string TitleKey => "MQTT";

    /// <inheritdoc />
    public override int Order => 300;

    /// <inheritdoc />
    public bool IsToggled
    {
        get => Client.IsEnabled;
        set
        {
            if (Client.IsEnabled == value)
            {
                return;
            }

            // Starting/stopping runs in the background; errors surface in the status line of the broker row.
            _ = Client.SetEnabledAsync(value);
        }
    }
}
