// BrowserGamepadMapper: pure translation of a browser Gamepad API snapshot ("standard" mapping) to BC2 input events.
using System;
using System.Collections.Generic;
using BrickController2.PlatformServices.InputDevice;
using static BrickController2.PlatformServices.InputDevice.InputDevices;

namespace BrickController2.Linux.Input;

/// <summary>
/// Maps the W3C "standard" gamepad layout to the event codes the BC2 profiles use (the same names as the WinUI mapper).
/// The browser reports Y axes with "down is positive", which is already the sign the Android events use, so no
/// inversion is applied (the WinUI inversion is specific to the Windows API).
/// </summary>
public static class BrowserGamepadMapper
{
    /// <summary>
    /// Every event code this mapper can produce, in a stable order. A full snapshot always contains all of them.
    /// </summary>
    public static readonly IReadOnlyList<(InputDeviceEventType Type, string Code)> AllCodes =
    [
        (InputDeviceEventType.Axis, "X"), (InputDeviceEventType.Axis, "Y"),
        (InputDeviceEventType.Axis, "Z"), (InputDeviceEventType.Axis, "Rz"),
        (InputDeviceEventType.Axis, "Brake"), (InputDeviceEventType.Axis, "Gas"),
        (InputDeviceEventType.Axis, "HatX"), (InputDeviceEventType.Axis, "HatY"),
        (InputDeviceEventType.Button, "ButtonA"), (InputDeviceEventType.Button, "ButtonB"),
        (InputDeviceEventType.Button, "ButtonX"), (InputDeviceEventType.Button, "ButtonY"),
        (InputDeviceEventType.Button, "ButtonL1"), (InputDeviceEventType.Button, "ButtonR1"),
        (InputDeviceEventType.Button, "ButtonStart"), (InputDeviceEventType.Button, "ButtonSelect"),
        (InputDeviceEventType.Button, "ButtonThumbl"), (InputDeviceEventType.Button, "ButtonThumbr"),
    ];

    // standard mapping button indexes
    private static readonly (int Index, string Code)[] ButtonMap =
    [
        (0, "ButtonA"), (1, "ButtonB"), (2, "ButtonX"), (3, "ButtonY"),
        (4, "ButtonL1"), (5, "ButtonR1"),
        (8, "ButtonSelect"), (9, "ButtonStart"),
        (10, "ButtonThumbl"), (11, "ButtonThumbr"),
    ];

    /// <summary>
    /// Translates one gamepad snapshot into a full set of event values.
    /// </summary>
    /// <param name="axes">Axis values (index 0..3 are the sticks); missing entries count as 0.</param>
    /// <param name="buttons">Button values 0..1 (index as in the standard mapping); missing entries count as released.</param>
    /// <returns>Value for every code in <see cref="AllCodes"/>.</returns>
    public static IReadOnlyDictionary<(InputDeviceEventType, string), float> Map(IReadOnlyList<float> axes, IReadOnlyList<float> buttons)
    {
        var result = new Dictionary<(InputDeviceEventType, string), float>
        {
            [(InputDeviceEventType.Axis, "X")] = Stick(axes, 0),
            [(InputDeviceEventType.Axis, "Y")] = Stick(axes, 1),
            [(InputDeviceEventType.Axis, "Z")] = Stick(axes, 2),
            [(InputDeviceEventType.Axis, "Rz")] = Stick(axes, 3),
            // analog triggers are buttons 6 (left) and 7 (right) with a value of 0..1
            [(InputDeviceEventType.Axis, "Brake")] = Trigger(buttons, 6),
            [(InputDeviceEventType.Axis, "Gas")] = Trigger(buttons, 7),
            // the D-pad is a pair of buttons per direction: up/left negative, down/right positive
            [(InputDeviceEventType.Axis, "HatY")] = Hat(buttons, positive: 13, negative: 12),
            [(InputDeviceEventType.Axis, "HatX")] = Hat(buttons, positive: 15, negative: 14),
        };

        foreach (var (index, code) in ButtonMap)
        {
            result[(InputDeviceEventType.Button, code)] = Value(buttons, index) > BUTTON_PRESSED_THRESHOLD ? BUTTON_PRESSED : BUTTON_RELEASED;
        }

        return result;
    }

    /// <summary>
    /// Stick axis with dead zone (0.05) and snap to +-1 above 0.95.
    /// </summary>
    private static float Stick(IReadOnlyList<float> values, int index) => AdjustControllerValue(Math.Clamp(Value(values, index), -1f, 1f));

    /// <summary>
    /// Trigger as axis 0..1 with the same dead zone and snap.
    /// </summary>
    private static float Trigger(IReadOnlyList<float> buttons, int index) => AdjustControllerValue(Math.Clamp(Value(buttons, index), 0f, 1f));

    /// <summary>
    /// D-pad pair as axis: positive button wins over negative.
    /// </summary>
    private static float Hat(IReadOnlyList<float> buttons, int positive, int negative)
    {
        if (Value(buttons, positive) > BUTTON_PRESSED_THRESHOLD)
        {
            return AXIS_MAX_VALUE;
        }

        return Value(buttons, negative) > BUTTON_PRESSED_THRESHOLD ? AXIS_MIN_VALUE : AXIS_ZERO_VALUE;
    }

    /// <summary>
    /// Reads a value tolerating short arrays and non-finite numbers.
    /// </summary>
    private static float Value(IReadOnlyList<float> values, int index)
        => index < values.Count && float.IsFinite(values[index]) ? values[index] : 0f;
}
