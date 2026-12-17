// A part of the client that listens to topics (stage 3: control); the client service owns the subscriptions.
using System.Collections.Generic;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// One topic filter to subscribe to.
/// </summary>
/// <param name="Filter">MQTT topic filter (may contain wildcards).</param>
/// <param name="Qos">Requested quality of service (0, 1 or 2).</param>
public sealed record MqttSubscription(string Filter, int Qos);

/// <summary>
/// What a subscriber may ask the client service to do while handling a message.
/// </summary>
public interface IMqttSessionActions
{
    /// <summary>
    /// Asks every feature to queue a complete snapshot again (like after a reconnect). Non-blocking.
    /// </summary>
    void RequestSnapshot();
}

/// <summary>
/// An <see cref="IMqttFeature"/> that also receives messages. Features that implement it are found by the client service;
/// the subscriptions are issued on every (re)connect (clean session: the broker forgets them when the connection ends).
/// </summary>
public interface IMqttSubscriber
{
    /// <summary>
    /// Filters to subscribe to, read after every connect. Empty while the feature is switched off, then nothing is subscribed.
    /// </summary>
    IReadOnlyList<MqttSubscription> Subscriptions { get; }

    /// <summary>
    /// A message arrived. Runs on the receive thread of the MQTT library: must return quickly and never block or throw.
    /// </summary>
    /// <param name="message">The message (<see cref="MqttReceived.Retain"/> is true for the replay of retained messages).</param>
    /// <param name="session">Actions the subscriber may request.</param>
    void OnMessage(MqttReceived message, IMqttSessionActions session);

    /// <summary>
    /// The broker answered a subscription request.
    /// </summary>
    /// <param name="subscription">The requested subscription.</param>
    /// <param name="granted">False when the broker refused it (for example because of an access control list).</param>
    void OnSubscribeResult(MqttSubscription subscription, bool granted);

    /// <summary>
    /// The connection to the broker was lost (or a connect attempt failed). May be called repeatedly for one loss.
    /// </summary>
    void OnConnectionLost();
}
