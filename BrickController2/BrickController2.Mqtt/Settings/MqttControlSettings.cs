// Setting of the MQTT control source (kept apart from IMqttSettings so the base MQTT block does not change).
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Whether MQTT may drive the models (default off).
/// </summary>
public interface IMqttControlSettings
{
    /// <summary>
    /// True when the MQTT controller exists and the control topics are subscribed. Off means no inbound subscription at all.
    /// </summary>
    bool AllowControl { get; set; }
}

/// <inheritdoc />
public sealed class MqttControlSettings : IMqttControlSettings
{
    private const string Section = "Mqtt";
    private const string Key = "AllowControl";

    private readonly IPreferencesService _preferences;

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="preferences">Backing storage (section "Mqtt").</param>
    public MqttControlSettings(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <inheritdoc />
    public bool AllowControl
    {
        get => _preferences.Get(Key, false, Section);
        set => _preferences.Set(Key, value, Section);
    }
}
