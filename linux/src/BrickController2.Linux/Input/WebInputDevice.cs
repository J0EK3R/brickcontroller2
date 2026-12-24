// WebInputDevice: one browser (circuit) acting as BC2 controller "Controller N".
using System.Collections.Generic;
using System.Linq;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;

namespace BrickController2.Linux.Input;

/// <summary>
/// An input device fed by a browser: the Gamepad API of the page and the on-screen pad both call <see cref="Submit"/>.
/// Only changed values are forwarded; <see cref="InputDeviceBase{T}.Stop"/> releases everything that is still held.
/// </summary>
public sealed class WebInputDevice : InputDeviceBase<object>
{
    /// <summary>
    /// Creates the device.
    /// </summary>
    /// <param name="service">Event service that receives the events.</param>
    /// <param name="number">Logical controller number, starting at 1.</param>
    /// <param name="name">Display name, for example "Web gamepad Chrome".</param>
    /// <param name="sourceId">Identifier of the browser circuit that feeds the device.</param>
    public WebInputDevice(IInputDeviceEventServiceInternal service, int number, string name, string sourceId)
        : base(service, new object())
    {
        InputDeviceNumber = number;
        InputDeviceId = InputDevices.GetControllerIdFromNumber(number);
        Name = name;
        SourceId = sourceId;
    }

    /// <summary>
    /// Identifier of the browser circuit that owns this device.
    /// </summary>
    public string SourceId { get; }

    /// <summary>
    /// Forwards the values that changed compared with the last submission.
    /// </summary>
    /// <param name="values">Event values (a full snapshot or just a few codes).</param>
    public void Submit(IReadOnlyDictionary<(InputDeviceEventType, string), float> values)
    {
        var changed = values
            .Where(pair => HasValueChanged(pair.Key.Item1, pair.Key.Item2, pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        RaiseEvent(changed);
    }
}
