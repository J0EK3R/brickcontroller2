// One message waiting in the outgoing queue.
namespace BrickController2.Mqtt.Connection;

/// <summary>
/// A message to publish. An empty payload together with <see cref="Retain"/> clears a retained topic.
/// </summary>
/// <param name="Topic">Full topic name.</param>
/// <param name="Payload">UTF-8 text payload.</param>
/// <param name="QosLevel">Quality of service 0, 1 or 2.</param>
/// <param name="Retain">Whether the broker keeps the message for late subscribers.</param>
public readonly record struct MqttOutgoing(string Topic, string Payload, int QosLevel, bool Retain);
