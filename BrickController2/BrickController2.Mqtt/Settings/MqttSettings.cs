// Persistent settings of the MQTT client (stored in the app preferences, section "Mqtt").
using System;
using BrickController2.Mqtt.Publishing;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// How the connection to the broker is secured.
/// </summary>
public enum MqttTlsMode
{
    /// <summary>
    /// No TLS (plain TCP, or <c>ws://</c>).
    /// </summary>
    Off,

    /// <summary>
    /// TLS with normal certificate validation.
    /// </summary>
    On,

    /// <summary>
    /// TLS that accepts any certificate (self-signed brokers; no protection against a man in the middle).
    /// </summary>
    AcceptAnyCertificate,
}

/// <summary>
/// Minimum level of the log lines forwarded to the broker.
/// </summary>
public enum MqttLogLevelSetting
{
    /// <summary>
    /// No log forwarding.
    /// </summary>
    Off,

    /// <summary>
    /// Errors only.
    /// </summary>
    Error,

    /// <summary>
    /// Warnings and errors (default).
    /// </summary>
    Warning,

    /// <summary>
    /// Information, warnings and errors.
    /// </summary>
    Info,

    /// <summary>
    /// Everything.
    /// </summary>
    Debug,
}

/// <summary>
/// Values the user can change on the settings page. The password is stored separately by <see cref="ISecretStore"/>.
/// </summary>
public interface IMqttSettings
{
    /// <summary>
    /// Whether the client is switched on (default false).
    /// </summary>
    bool Enabled { get; set; }

    /// <summary>
    /// Broker address as typed (see <see cref="MqttBrokerAddress"/>); empty when not set.
    /// </summary>
    string Broker { get; set; }

    /// <summary>
    /// TLS mode (default off).
    /// </summary>
    MqttTlsMode Tls { get; set; }

    /// <summary>
    /// User name; empty means anonymous.
    /// </summary>
    string User { get; set; }

    /// <summary>
    /// Topic prefix; reads the default <c>bc2/&lt;device name&gt;</c> until the user stored one. Writing an empty text restores the default.
    /// </summary>
    string TopicPrefix { get; set; }

    /// <summary>
    /// Client id; generated and stored on first use, so it stays stable.
    /// </summary>
    string ClientId { get; set; }

    /// <summary>
    /// Minimum level of forwarded log lines (default warning).
    /// </summary>
    MqttLogLevelSetting LogLevel { get; set; }
}

/// <inheritdoc />
public sealed class MqttSettings : IMqttSettings
{
    private const string Section = "Mqtt";

    private readonly IPreferencesService _preferences;
    private readonly IMqttEnvironment _environment;

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="preferences">Backing storage.</param>
    /// <param name="environment">Source of the device name for the default prefix.</param>
    public MqttSettings(IPreferencesService preferences, IMqttEnvironment environment)
    {
        _preferences = preferences;
        _environment = environment;
    }

    /// <inheritdoc />
    public bool Enabled
    {
        get => _preferences.Get("Enabled", false, Section);
        set => _preferences.Set("Enabled", value, Section);
    }

    /// <inheritdoc />
    public string Broker
    {
        get => _preferences.Get("Broker", string.Empty, Section);
        set => _preferences.Set("Broker", value.Trim(), Section);
    }

    /// <inheritdoc />
    public MqttTlsMode Tls
    {
        get => ReadEnum("Tls", MqttTlsMode.Off);
        set => _preferences.Set("Tls", value.ToString(), Section);
    }

    /// <inheritdoc />
    public string User
    {
        get => _preferences.Get("User", string.Empty, Section);
        set => _preferences.Set("User", value.Trim(), Section);
    }

    /// <inheritdoc />
    public string TopicPrefix
    {
        get
        {
            var stored = _preferences.Get("TopicPrefix", string.Empty, Section);
            return stored.Length > 0 ? stored : MqttTopics.DefaultPrefix(_environment.DeviceName);
        }

        set => _preferences.Set("TopicPrefix", MqttTopics.Normalize(value), Section);
    }

    /// <inheritdoc />
    public string ClientId
    {
        get
        {
            var stored = _preferences.Get("ClientId", string.Empty, Section);
            if (stored.Length > 0)
            {
                return stored;
            }

            // First use: generate "bc2-" plus 8 hex digits and keep it.
            var generated = $"bc2-{Guid.NewGuid().ToString("N")[..8]}";
            _preferences.Set("ClientId", generated, Section);
            return generated;
        }

        set => _preferences.Set("ClientId", value.Trim(), Section);
    }

    /// <inheritdoc />
    public MqttLogLevelSetting LogLevel
    {
        get => ReadEnum("LogLevel", MqttLogLevelSetting.Warning);
        set => _preferences.Set("LogLevel", value.ToString(), Section);
    }

    // Enums are stored by name so reordering the enum cannot change stored settings.
    private T ReadEnum<T>(string key, T fallback) where T : struct, Enum
        => Enum.TryParse<T>(_preferences.Get(key, string.Empty, Section), out var value) && Enum.IsDefined(value) ? value : fallback;
}
