// Marks code that runs on the sender task so the log pipeline can ignore what it produces.
using System.Threading;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// Loop guard of the log forwarding: anything logged while the sender task works (for example by the transport)
/// must never be published again, otherwise one error would feed itself.
/// </summary>
public static class MqttSendContext
{
    private static readonly AsyncLocal<bool> InSender = new();

    /// <summary>
    /// Whether the current execution flow belongs to the sender task.
    /// </summary>
    public static bool IsSending => InSender.Value;

    /// <summary>
    /// Marks the current execution flow (and everything it starts) as the sender task.
    /// </summary>
    public static void MarkSender() => InSender.Value = true;
}
