// Turns the settings into connection options: host forms, ports, TLS modes, credentials and the Last Will.
using System;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// Creates <see cref="MqttConnectOptions"/> from <see cref="IMqttSettings"/>. Pure logic, no library types.
/// </summary>
public static class MqttConnectionOptionsFactory
{
    /// <summary>
    /// Keep-alive period of the connection.
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Builds the options.
    /// </summary>
    /// <param name="settings">The settings.</param>
    /// <param name="password">The password from the secret store (null or empty for none).</param>
    /// <param name="topics">Topic builder (the prefix must already be set).</param>
    /// <param name="options">The options on success.</param>
    /// <param name="error">A user readable reason on failure.</param>
    /// <returns>False when the settings are incomplete or invalid.</returns>
    public static bool TryCreate(IMqttSettings settings, string? password, MqttTopics topics, out MqttConnectOptions options, out string error)
    {
        options = null!;
        var tls = settings.Tls != MqttTlsMode.Off;
        if (!MqttBrokerAddress.TryParse(settings.Broker, tls, out var address))
        {
            error = string.IsNullOrWhiteSpace(settings.Broker) ? "no broker configured" : "invalid broker address";
            return false;
        }

        var user = string.IsNullOrEmpty(settings.User) ? null : settings.User;
        options = new MqttConnectOptions(
            address,
            tls || address.ImpliesTls,
            settings.Tls == MqttTlsMode.AcceptAnyCertificate,
            user,
            user is null || string.IsNullOrEmpty(password) ? null : password,
            settings.ClientId,
            KeepAlive,
            topics.Status,
            MqttPayloads.Status(false));
        error = string.Empty;
        return true;
    }
}
