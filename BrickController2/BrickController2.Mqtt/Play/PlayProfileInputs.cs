// Finds the axes and buttons of a controller profile that the MQTT controller can drive.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.CreationManagement;
using BrickController2.Mqtt.Control;
using BrickController2.PlatformServices.InputDevice;

namespace BrickController2.Mqtt.Play;

/// <summary>
/// Pure helper: which input codes of a profile can be set over MQTT.
/// </summary>
public static class PlayProfileInputs
{
    /// <summary>
    /// Most axes (and, separately, buttons) that are offered.
    /// </summary>
    public const int MaxCodes = 32;

    /// <summary>
    /// Collects the codes of the profile's events. Events of "any controller" (empty controller id, old mappings) and of the
    /// MQTT controller count; events mapped to another specific controller (a gamepad) are not offered. Codes that fail the
    /// MQTT code validation are skipped.
    /// </summary>
    /// <param name="profile">The profile; null yields empty lists.</param>
    /// <returns>Sorted distinct axis codes and button codes, each at most <see cref="MaxCodes"/>.</returns>
    public static (IReadOnlyList<string> Axes, IReadOnlyList<string> Buttons) From(ControllerProfile? profile)
    {
        if (profile is null)
        {
            return ([], []);
        }

        var usable = profile.ControllerEvents
            .Where(e => e.ControllerId.Length == 0 || e.ControllerId == MqttControlOptions.InputDeviceId)
            .Where(e => MqttControlParser.IsValidCode(e.EventCode))
            .ToList();
        return (Codes(usable, InputDeviceEventType.Axis), Codes(usable, InputDeviceEventType.Button));
    }

    // Distinct codes of one event type, ordinal sort (stable output for the change detection), capped.
    private static IReadOnlyList<string> Codes(List<ControllerEvent> events, InputDeviceEventType type)
        => [.. events.Where(e => e.EventType == type).Select(e => e.EventCode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxCodes)];
}
