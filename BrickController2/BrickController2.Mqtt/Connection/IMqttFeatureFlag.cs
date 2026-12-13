// Seam that lets a feature of another block report itself in the "features" object of the info topic.
namespace BrickController2.Mqtt.Connection;

/// <summary>
/// Names a capability that is shown in <c>P/info</c> under <c>features</c> (for example <c>values</c> or <c>control</c>).
/// Implemented by features that live in other blocks; the info publisher reads the flags when it publishes a snapshot.
/// </summary>
public interface IMqttFeatureFlag
{
    /// <summary>
    /// Name in the <c>features</c> object (<c>values</c> or <c>control</c>).
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Whether the capability is switched on right now.
    /// </summary>
    bool IsEnabled { get; }
}
