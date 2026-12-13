// Settings row "MQTT log level": Off / Error / Warning / Info / Debug.
using System;
using BrickController2.Mqtt.Connection;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Minimum level of the log lines published to <c>P/log/&lt;level&gt;</c> (default Warning). Log lines can contain
/// device addresses or creation names; "Off" disables the forwarding.
/// </summary>
public sealed class MqttLogLevelSettingsItem : MqttChoiceSettingsItemBase<MqttLogLevelSetting>
{
    private readonly IMqttSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the selection dialog.</param>
    /// <param name="translationService">Translates dialog texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttLogLevelSettingsItem(IMqttSettings settings, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, Action<Action> dispatch)
        : base(client, dialogService, translationService, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => "MQTT log level";

    /// <inheritdoc />
    public override int Order => 370;

    /// <inheritdoc />
    protected override MqttLogLevelSetting Current
    {
        get => _settings.LogLevel;
        set => _settings.LogLevel = value;
    }

    /// <inheritdoc />
    protected override string Describe(MqttLogLevelSetting choice) => choice.ToString();
}
