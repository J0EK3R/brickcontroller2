// Settings of the Home Assistant discovery (kept apart from IMqttSettings so the base MQTT block does not change).
using System;
using BrickController2.Mqtt.Publishing;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Whether and where the Home Assistant MQTT discovery configs are published.
/// </summary>
public interface IMqttDiscoverySettings
{
    /// <summary>
    /// Default discovery prefix of Home Assistant.
    /// </summary>
    public const string DefaultPrefix = "homeassistant";

    /// <summary>
    /// True when the retained discovery configs are published and the Home Assistant birth topic is subscribed (default on).
    /// </summary>
    bool Enabled { get; set; }

    /// <summary>
    /// Discovery prefix; reads <see cref="DefaultPrefix"/> until the user stored one. Writing an empty text restores the default.
    /// </summary>
    string Prefix { get; set; }

    /// <summary>
    /// Stable id of this app installation (<c>bc2_</c> plus 8 hex digits), generated on first use. It is part of every
    /// Home Assistant unique id, so neither a changed client id nor a changed topic prefix duplicates the entities.
    /// </summary>
    string InstanceId { get; }
}

/// <inheritdoc />
public sealed class MqttDiscoverySettings : IMqttDiscoverySettings
{
    private const string Section = "Mqtt";

    private readonly IPreferencesService _preferences;

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="preferences">Backing storage (section "Mqtt").</param>
    public MqttDiscoverySettings(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <inheritdoc />
    public bool Enabled
    {
        get => _preferences.Get("DiscoveryEnabled", true, Section);
        set => _preferences.Set("DiscoveryEnabled", value, Section);
    }

    /// <inheritdoc />
    public string Prefix
    {
        get
        {
            var stored = _preferences.Get("DiscoveryPrefix", string.Empty, Section);
            return stored.Length > 0 ? stored : IMqttDiscoverySettings.DefaultPrefix;
        }

        set => _preferences.Set("DiscoveryPrefix", MqttTopics.Normalize(value), Section);
    }

    /// <inheritdoc />
    public string InstanceId
    {
        get
        {
            var stored = _preferences.Get("DiscoveryInstanceId", string.Empty, Section);
            if (stored.Length > 0)
            {
                return stored;
            }

            // First use: "bc2_" plus 8 hex digits (only [a-z0-9_], valid in an HA node id) and keep it.
            var generated = $"bc2_{Guid.NewGuid().ToString("N")[..8]}";
            _preferences.Set("DiscoveryInstanceId", generated, Section);
            return generated;
        }
    }
}
