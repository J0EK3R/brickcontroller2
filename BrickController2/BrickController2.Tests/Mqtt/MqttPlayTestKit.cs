// Helpers of the play info tests: a controllable play source and profile/creation builders.
using System;
using System.Linq;
using BrickController2.CreationManagement;
using BrickController2.Mqtt.Play;
using BrickController2.PlatformServices.InputDevice;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Play source that tests drive by hand.
/// </summary>
public sealed class FakePlaySource : IMqttPlayInfoSource
{
    /// <inheritdoc />
    public event Action? Changed;

    /// <inheritdoc />
    public MqttPlayInfo? Current { get; private set; }

    /// <summary>
    /// Number of handlers attached to <see cref="Changed"/>.
    /// </summary>
    public int Handlers => Changed?.GetInvocationList().Length ?? 0;

    /// <summary>
    /// Sets what is played and raises <see cref="Changed"/>.
    /// </summary>
    public void Set(MqttPlayInfo? play)
    {
        Current = play;
        Changed?.Invoke();
    }

    /// <summary>
    /// Shorthand for a played creation.
    /// </summary>
    public static MqttPlayInfo Play(string creation, string profile, string[] axes, string[] buttons) => new(creation, profile, axes, buttons);
}

/// <summary>
/// Builders of core objects for the tests.
/// </summary>
public static class PlayBuilders
{
    /// <summary>
    /// A profile with the given events.
    /// </summary>
    public static ControllerProfile Profile(string name, params (InputDeviceEventType Type, string Code, string ControllerId)[] events)
    {
        var profile = new ControllerProfile { Name = name };
        foreach (var (type, code, controllerId) in events)
        {
            profile.ControllerEvents.Add(new ControllerEvent { EventType = type, EventCode = code, ControllerId = controllerId });
        }

        return profile;
    }

    /// <summary>
    /// A creation with profiles.
    /// </summary>
    public static Creation Creation(string name, params ControllerProfile[] profiles)
    {
        var creation = new Creation { Name = name };
        foreach (var profile in profiles)
        {
            creation.ControllerProfiles.Add(profile);
        }

        return creation;
    }
}
