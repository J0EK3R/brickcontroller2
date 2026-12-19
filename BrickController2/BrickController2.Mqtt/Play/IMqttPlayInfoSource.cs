// What is played right now, as far as MQTT needs to know (a seam so the publishers and their tests do not need the core registry).
using System;
using System.Collections.Generic;

namespace BrickController2.Mqtt.Play;

/// <summary>
/// The creation and profile that a Play page plays, with the MQTT-capable inputs of the profile.
/// </summary>
/// <param name="Creation">Name of the creation.</param>
/// <param name="Profile">Name of the active controller profile (empty when none is selected).</param>
/// <param name="Axes">Sorted distinct axis codes the profile maps from the MQTT controller (or from any controller).</param>
/// <param name="Buttons">Sorted distinct button codes the profile maps from the MQTT controller (or from any controller).</param>
public sealed record MqttPlayInfo(string Creation, string Profile, IReadOnlyList<string> Axes, IReadOnlyList<string> Buttons);

/// <summary>
/// Source of the played creation. The production implementation reads the core registry of running playbacks; tests use a fake.
/// </summary>
public interface IMqttPlayInfoSource
{
    /// <summary>
    /// The creation that is open on a Play page right now; null when nothing is played. May be read from any thread.
    /// </summary>
    MqttPlayInfo? Current { get; }

    /// <summary>
    /// Raised when a creation was opened or closed or the profile changed. May be raised on any thread; handlers must not block.
    /// </summary>
    event Action? Changed;
}
