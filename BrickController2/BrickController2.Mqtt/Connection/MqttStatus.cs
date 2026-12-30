// Connection state shown on the settings page.
namespace BrickController2.Mqtt.Connection;

/// <summary>
/// State of the MQTT client service.
/// </summary>
public enum MqttState
{
    /// <summary>
    /// Switched off.
    /// </summary>
    Stopped,

    /// <summary>
    /// First connection attempt of a session is running.
    /// </summary>
    Connecting,

    /// <summary>
    /// Connected to the broker.
    /// </summary>
    Connected,

    /// <summary>
    /// The connection was lost (or failed); waiting for the next attempt.
    /// </summary>
    Reconnecting,

    /// <summary>
    /// Cannot connect for a reason shown in <see cref="MqttStatus.Error"/> (bad settings, rejected credentials).
    /// </summary>
    Error,
}

/// <summary>
/// State plus the last error text.
/// </summary>
/// <param name="State">The state.</param>
/// <param name="Error">Error text; the last failure while reconnecting, the reason while in <see cref="MqttState.Error"/>.</param>
public sealed record MqttStatus(MqttState State, string? Error = null)
{
    /// <summary>
    /// Short text for the status line of the settings page.
    /// </summary>
    public string Text => State switch
    {
        MqttState.Connected => "Connected",
        MqttState.Connecting => "Connecting...",
        MqttState.Reconnecting => Error is null ? "Reconnecting..." : $"Reconnecting... ({Error})",
        MqttState.Error => $"Error: {Error}",
        _ => string.Empty,
    };
}
