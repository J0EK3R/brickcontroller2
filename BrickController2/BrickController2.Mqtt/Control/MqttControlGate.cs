// Switch that tells the input device service whether an "MQTT 1" controller may exist.
namespace BrickController2.Mqtt.Control;

/// <summary>
/// Read side of the gate: whether MQTT control is switched on in the current session.
/// </summary>
public interface IMqttControlGate
{
    /// <summary>
    /// True while control is allowed (setting on) and a session is running. The controller device exists only then.
    /// </summary>
    bool IsActive { get; }
}

/// <summary>
/// The gate itself, a singleton written by <see cref="MqttControlFeature"/> and read by <see cref="MqttInputDeviceService"/>.
/// A separate object, so the feature (which uses the service) and the service (which asks the gate) do not depend on each other.
/// </summary>
public sealed class MqttControlGate : IMqttControlGate
{
    private volatile bool _isActive;

    /// <inheritdoc />
    public bool IsActive => _isActive;

    /// <summary>
    /// Opens or closes the gate.
    /// </summary>
    /// <param name="active">Whether control is active.</param>
    public void Set(bool active) => _isActive = active;
}
