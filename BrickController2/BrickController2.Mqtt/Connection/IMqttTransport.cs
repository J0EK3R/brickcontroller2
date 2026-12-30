// Seam between the client logic and the MQTT library: everything except MqttNetTransport is tested with a fake.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Mqtt.Settings;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// All connection parameters, already resolved from the settings (library independent).
/// </summary>
/// <param name="Address">Parsed broker address.</param>
/// <param name="UseTls">Whether TLS is used (also true for <c>wss://</c>).</param>
/// <param name="AcceptAnyCertificate">Whether any server certificate is accepted.</param>
/// <param name="User">User name or null for anonymous.</param>
/// <param name="Password">Password or null.</param>
/// <param name="ClientId">MQTT client id.</param>
/// <param name="KeepAlive">Keep-alive period.</param>
/// <param name="WillTopic">Last Will topic.</param>
/// <param name="WillPayload">Last Will payload.</param>
public sealed record MqttConnectOptions(
    MqttBrokerAddress Address,
    bool UseTls,
    bool AcceptAnyCertificate,
    string? User,
    string? Password,
    string ClientId,
    TimeSpan KeepAlive,
    string WillTopic,
    string WillPayload)
{
    // The password must never end up in logs or status texts, even if the record is printed by accident.
    /// <inheritdoc />
    public override string ToString() => $"{Address.Host}:{Address.Port} client={ClientId} user={User ?? "-"} tls={UseTls}";
}

/// <summary>
/// A message received from the broker.
/// </summary>
/// <param name="Topic">Topic name.</param>
/// <param name="Payload">UTF-8 text payload.</param>
/// <param name="Retain">Whether the broker marked the message as retained.</param>
public readonly record struct MqttReceived(string Topic, string Payload, bool Retain);

/// <summary>
/// The broker rejected the credentials (bad user/password or not authorised). Retrying cannot help.
/// </summary>
public sealed class MqttAuthorizationException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="message">What the broker answered.</param>
    public MqttAuthorizationException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// One connection to a broker. Implemented over MQTTnet by <see cref="MqttNetTransport"/>.
/// </summary>
public interface IMqttTransport
{
    /// <summary>
    /// Raised when the connection is lost or closed (also after an orderly disconnect).
    /// </summary>
    event EventHandler? Disconnected;

    /// <summary>
    /// Raised for every message received on a subscription.
    /// </summary>
    event EventHandler<MqttReceived>? MessageReceived;

    /// <summary>
    /// Whether the transport currently has a connection.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Connects (including the Last Will).
    /// </summary>
    /// <exception cref="MqttAuthorizationException">The broker rejected the credentials.</exception>
    Task ConnectAsync(MqttConnectOptions options, CancellationToken token);

    /// <summary>
    /// Disconnects in an orderly way (the broker does not send the Last Will).
    /// </summary>
    Task DisconnectAsync(CancellationToken token);

    /// <summary>
    /// Publishes one message.
    /// </summary>
    Task PublishAsync(MqttOutgoing message, CancellationToken token);

    /// <summary>
    /// Subscribes to a topic filter.
    /// </summary>
    /// <returns>True when the broker granted the subscription, false when it refused it (for example by an access control list).</returns>
    Task<bool> SubscribeAsync(string filter, int qos, CancellationToken token);
}
