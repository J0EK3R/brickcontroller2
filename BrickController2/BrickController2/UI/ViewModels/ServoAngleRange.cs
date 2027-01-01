// Small pure helpers for the max servo angle editors of the channel setup page and the controller action page.
// A device may offer a much larger max servo angle than the 180 degrees of the slider (see
// Device.GetMaxServoAngleLimit); these helpers keep the clamp, parse and format rules in one testable place.

using BrickController2.CreationManagement;
using System;
using System.Globalization;

namespace BrickController2.UI.ViewModels;

/// <summary>
/// Rules for the max servo angle of a channel: slider range, number field input and turns display.
/// </summary>
public static class ServoAngleRange
{
    /// <summary>
    /// Largest value of the slider in degrees, larger values are entered in the number field.
    /// </summary>
    public const int SliderMaximum = ControllerDefaults.DEFAULT_MAX_SERVO_ANGLE_LIMIT;

    /// <summary>
    /// Step of the slider in degrees (the <c>Step</c> of the sliders in the XAML of both pages).
    /// </summary>
    public const int SliderStep = 5;

    /// <summary>
    /// True if a value written by the slider is only the echo of the value the slider shows for the stored angle anyway.
    /// The slider shows the stored angle capped to <see cref="SliderMaximum"/> and rounded to <see cref="SliderStep"/>,
    /// and a native slider may report such a programmatic change back through the two-way binding (for example 3600
    /// comes back as 180, 93 as 95). Storing the echo would replace a typed value. Only a value that differs from what
    /// is shown is a real move of the user.
    /// </summary>
    /// <param name="stored">Currently stored max servo angle in degrees.</param>
    /// <param name="written">Value written back by the slider.</param>
    public static bool IsSliderEcho(int stored, int written)
        => written == (int)(Math.Round(ToSliderValue(stored) / (double)SliderStep) * SliderStep);

    /// <summary>
    /// True if the device offers more than the slider range for the channel.
    /// </summary>
    /// <param name="limit">Limit of the device in degrees.</param>
    public static bool IsExtended(int limit) => limit > SliderMaximum;

    /// <summary>
    /// Value shown by the slider: a stored larger value is shown as full scale, but not changed.
    /// </summary>
    /// <param name="angle">Stored max servo angle in degrees.</param>
    public static int ToSliderValue(int angle) => Math.Min(angle, SliderMaximum);

    /// <summary>
    /// Reduces an angle to the limit of the device. The value is never raised.
    /// </summary>
    /// <param name="angle">Stored max servo angle in degrees.</param>
    /// <param name="limit">Limit of the device in degrees.</param>
    public static int ClampToLimit(int angle, int limit) => Math.Min(angle, limit);

    /// <summary>
    /// Parses the text of the number field (digits only) and limits the value to 1..limit
    /// (0 would silently fall back to the default angle in the devices, so it is never stored).
    /// </summary>
    /// <param name="text">Text typed by the user.</param>
    /// <param name="limit">Limit of the device in degrees.</param>
    /// <param name="angle">Parsed and limited angle.</param>
    /// <returns>False if the text is not a whole non-negative number (nothing to apply).</returns>
    public static bool TryParse(string? text, int limit, out int angle)
    {
        angle = 0;
        // a value too large for an int is a number as well, so it is limited and not rejected
        if (!decimal.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        angle = (int)Math.Clamp(parsed, 1, limit);
        return true;
    }

    /// <summary>
    /// Result of finishing the input in the number field: the typed text if it is a valid number (limited to 1..limit),
    /// otherwise (nothing typed, empty or invalid text) the stored value, so the field falls back to what is saved.
    /// </summary>
    /// <param name="pendingText">Text typed but not committed yet, null if the user did not type.</param>
    /// <param name="stored">Currently stored max servo angle in degrees.</param>
    /// <param name="limit">Limit of the device in degrees.</param>
    public static int Commit(string? pendingText, int stored, int limit)
        => pendingText is not null && TryParse(pendingText, limit, out var angle) ? angle : stored;

    /// <summary>
    /// Number of turns of an angle with at most one decimal, in the given culture (180 degrees = "0.5").
    /// </summary>
    /// <param name="angle">Angle in degrees.</param>
    /// <param name="culture">Culture of the decimal separator.</param>
    public static string FormatTurns(int angle, CultureInfo culture)
        => (angle / 360.0).ToString("0.#", culture);
}
