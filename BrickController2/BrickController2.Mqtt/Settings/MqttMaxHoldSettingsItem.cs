// Settings row "MQTT max hold time": 5 / 10 / 20 / 30 / 60 seconds.
using System;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// The choices of the maximum hold time; the enum value is the number of seconds.
/// </summary>
public enum MqttMaxHoldChoice
{
    /// <summary>
    /// 5 seconds.
    /// </summary>
    Seconds5 = 5,

    /// <summary>
    /// 10 seconds (default).
    /// </summary>
    Seconds10 = 10,

    /// <summary>
    /// 20 seconds.
    /// </summary>
    Seconds20 = 20,

    /// <summary>
    /// 30 seconds.
    /// </summary>
    Seconds30 = 30,

    /// <summary>
    /// 60 seconds.
    /// </summary>
    Seconds60 = 60,
}

/// <summary>
/// Longest time a hold message (<c>.../hold</c> input topics) may keep a value; it is also the duration of the Home Assistant
/// entities. A change restarts the connection (the discovery entities show the duration).
/// </summary>
public sealed class MqttMaxHoldSettingsItem : MqttChoiceSettingsItemBase<MqttMaxHoldChoice>
{
    private readonly IMqttControlSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The control settings.</param>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the selection dialog.</param>
    /// <param name="translationService">Translates the shared dialog words (Ok / Cancel).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttMaxHoldSettingsItem(IMqttControlSettings settings, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, dialogService, translationService, texts, dispatch)
    {
        _settings = settings;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT max hold time");

    /// <inheritdoc />
    public override int Order => 391;

    /// <summary>
    /// Rarely changed: shown in the collapsed "Advanced" sub-area.
    /// </summary>
    public override bool IsAdvanced => true;

    /// <summary>
    /// The hold time only matters while MQTT may control the devices.
    /// </summary>
    public override bool IsVisible => base.IsVisible && _settings.AllowControl;

    /// <inheritdoc />
    protected override MqttMaxHoldChoice Current
    {
        get => (MqttMaxHoldChoice)_settings.MaxHoldSeconds;
        set => _settings.MaxHoldSeconds = (int)value;
    }

    /// <inheritdoc />
    protected override string Describe(MqttMaxHoldChoice choice) => Texts.Format("{0} s", (int)choice);
}
