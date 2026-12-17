// A part of the client that publishes data (status, devices, log lines).
namespace BrickController2.Mqtt.Connection;

/// <summary>
/// A publisher plugged into <see cref="MqttClientService"/>. The service starts all features when a session begins,
/// asks them for a complete snapshot after every (re)connect and stops them at the end of the session.
/// </summary>
public interface IMqttFeature
{
    /// <summary>
    /// A session begins (attach to event sources). Called before the first connection attempt.
    /// </summary>
    void Start();

    /// <summary>
    /// The session ends (detach from event sources). Also called when <see cref="Start"/> of this or a later feature failed, so it must
    /// cope with a feature that is not started or only half started, and must be safe to call twice.
    /// </summary>
    void Stop();

    /// <summary>
    /// The broker connection is (re)established: queue every topic this feature owns, ignoring change detection.
    /// </summary>
    void PublishSnapshot();
}
