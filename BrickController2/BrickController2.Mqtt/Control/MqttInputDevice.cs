// The "MQTT 1" controller: an input device on the upstream input device infrastructure, fed by MQTT messages.
using System;
using System.Collections.Generic;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// The "native device" of <see cref="MqttInputDevice"/>: there is no hardware, so it only carries the callback that tells the
/// control feature that the input device manager removed the device.
/// </summary>
public sealed class MqttControlEndpoint
{
    /// <summary>
    /// Creates the endpoint.
    /// </summary>
    /// <param name="stopped">Called after the device was stopped by the input device manager (removal), not on <see cref="MqttInputDevice.ReleaseAll"/>.</param>
    public MqttControlEndpoint(Action stopped)
    {
        Stopped = stopped;
    }

    /// <summary>
    /// Called after the device was stopped by its owner.
    /// </summary>
    public Action Stopped { get; }
}

/// <summary>
/// Input device whose events come from MQTT. It plugs into the existing mapping (controller profiles, mapping dialog, tester
/// page) exactly like a physical gamepad: events carry <see cref="MqttControlOptions.InputDeviceId"/>.
/// Events must be raised on the UI thread, like the gamepads do (the pump of the feature takes care of that).
/// </summary>
public sealed class MqttInputDevice : InputDeviceBase<MqttControlEndpoint>
{
    // codes seen so far: the base class never forgets a key, so the number of keys is capped
    private readonly HashSet<(InputDeviceEventType, string)> _codes = [];

    /// <summary>
    /// Creates the device.
    /// </summary>
    /// <param name="service">The input device manager, used by the base class to raise events.</param>
    /// <param name="endpoint">The endpoint with the stop callback.</param>
    public MqttInputDevice(IInputDeviceEventServiceInternal service, MqttControlEndpoint endpoint)
        : base(service, endpoint)
    {
        InputDeviceId = MqttControlOptions.InputDeviceId;
        InputDeviceNumber = MqttControlOptions.ControllerNumber;
        Name = MqttControlOptions.InputDeviceName;
    }

    /// <summary>
    /// Raises an event when the value of the input changed (the base class remembers the last value).
    /// </summary>
    /// <param name="type">Button or axis.</param>
    /// <param name="code">Input code.</param>
    /// <param name="value">Button: 1 or 0. Axis: -1..1.</param>
    /// <returns>False when the value was ignored (unchanged, or too many distinct codes).</returns>
    public bool Offer(InputDeviceEventType type, string code, float value)
    {
        if (!_codes.Contains((type, code)) && _codes.Count >= MqttControlOptions.MaxCodes)
        {
            return false;
        }

        _codes.Add((type, code));
        if (!HasValueChanged(type, code, value))
        {
            return false;
        }

        RaiseEvent(new Dictionary<(InputDeviceEventType, string), float> { [(type, code)] = value });
        return true;
    }

    /// <summary>
    /// Raises the neutral value of everything that is not neutral and forgets the values. The device stays registered.
    /// </summary>
    public void ReleaseAll() => base.Stop();

    /// <inheritdoc />
    public override void Start()
    {
        _codes.Clear();
        base.Start();
    }

    /// <summary>
    /// The manager removes the device: raises the releases, then tells the feature (it blocks the held inputs).
    /// </summary>
    public override void Stop()
    {
        base.Stop();
        InputDeviceDevice.Stopped();
    }
}
