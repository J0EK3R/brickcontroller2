// What the settings rows need from the client service.
using System;
using System.Threading.Tasks;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// Control surface of the MQTT client for the settings page.
/// </summary>
public interface IMqttClientService
{
    /// <summary>
    /// Raised (from background threads) when <see cref="Status"/> changed.
    /// </summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// Current state.
    /// </summary>
    MqttStatus Status { get; }

    /// <summary>
    /// Whether the user switched the client on.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Switches the client on or off and applies the change.
    /// </summary>
    /// <param name="enabled">The new state.</param>
    Task SetEnabledAsync(bool enabled);

    /// <summary>
    /// Applies changed settings: stops a running session and starts a new one when enabled.
    /// </summary>
    Task RestartAsync();
}
