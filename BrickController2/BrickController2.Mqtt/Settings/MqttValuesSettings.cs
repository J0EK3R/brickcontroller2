// Setting of the channel value publishing (kept apart from IMqttSettings so the base MQTT block does not change).
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Whether the actual output values of the device channels are published (default on).
/// </summary>
public interface IMqttValuesSettings
{
    /// <summary>
    /// True when <c>P/device/&lt;tid&gt;/channel/&lt;n&gt;</c> is published.
    /// </summary>
    bool PublishValues { get; set; }
}

/// <inheritdoc />
public sealed class MqttValuesSettings : IMqttValuesSettings
{
    private const string Section = "Mqtt";
    private const string Key = "PublishValues";

    private readonly IPreferencesService _preferences;

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="preferences">Backing storage (section "Mqtt").</param>
    public MqttValuesSettings(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <inheritdoc />
    public bool PublishValues
    {
        get => _preferences.Get(Key, true, Section);
        set => _preferences.Set(Key, value, Section);
    }
}
