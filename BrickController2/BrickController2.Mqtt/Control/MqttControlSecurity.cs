// Plain-text assessment of the connection security for the control source (pure, no side effects).
using System;
using System.Net;
using BrickController2.Mqtt.Settings;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// Decides whether the current broker settings deserve a warning while control is on.
/// </summary>
public static class MqttControlSecurity
{
    /// <summary>
    /// Describes a weakness of the connection, or returns null when there is none to report.
    /// Anonymous login and a non-loopback broker without TLS are weak: anyone on the network could drive the models.
    /// </summary>
    /// <param name="settings">The MQTT connection settings.</param>
    public static string? Warning(IMqttSettings settings)
    {
        var anonymous = string.IsNullOrWhiteSpace(settings.User);
        var tls = settings.Tls != MqttTlsMode.Off;
        var loopback = false;
        if (MqttBrokerAddress.TryParse(settings.Broker, tls, out var address))
        {
            tls |= address.ImpliesTls;
            loopback = string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(address.Host, out var ip) && IPAddress.IsLoopback(ip));
        }

        if (anonymous)
        {
            return "control is on and the broker login is anonymous: anyone who can reach the broker can drive the models";
        }

        return !tls && !loopback
            ? "control is on and the connection to the broker is not encrypted: credentials and commands can be read and forged on the network"
            : null;
    }
}
