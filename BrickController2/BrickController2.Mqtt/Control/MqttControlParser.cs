// Pure parser of the control topics: topic + payload in, a validated input (or the reason it was rejected) out.
using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BrickController2.PlatformServices.InputDevice;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// What a received control message is.
/// </summary>
public enum MqttControlKind
{
    /// <summary>
    /// Not a valid control message, see <see cref="MqttControlParse.Rejection"/>.
    /// </summary>
    Invalid,

    /// <summary>
    /// <c>input/1/button/&lt;code&gt;</c>: value 1 (pressed) or 0 (released).
    /// </summary>
    Button,

    /// <summary>
    /// <c>input/1/axis/&lt;code&gt;</c>: value -1..1.
    /// </summary>
    Axis,

    /// <summary>
    /// <c>input/1/alive</c>: session heartbeat; value 1 arms/keeps it, 0 disarms it.
    /// </summary>
    Alive,

    /// <summary>
    /// <c>cmd/stop_all</c>.
    /// </summary>
    StopAll,

    /// <summary>
    /// <c>cmd/refresh</c>.
    /// </summary>
    Refresh,
}

/// <summary>
/// Why a message was rejected (counted per reason for the summary log line and the tests).
/// </summary>
public enum MqttControlRejection
{
    /// <summary>
    /// Not rejected.
    /// </summary>
    None,

    /// <summary>
    /// The topic is not below the current prefix.
    /// </summary>
    WrongPrefix,

    /// <summary>
    /// <c>input/&lt;n&gt;</c> with a controller number other than 1.
    /// </summary>
    WrongController,

    /// <summary>
    /// Unknown topic structure below the prefix or an unknown <c>cmd</c> name.
    /// </summary>
    UnknownTopic,

    /// <summary>
    /// The input code is empty, too long or contains characters outside <c>[A-Za-z0-9_.-]</c>.
    /// </summary>
    InvalidCode,

    /// <summary>
    /// The payload is not a usable value (not a number, not finite, not a known word).
    /// </summary>
    InvalidValue,

    /// <summary>
    /// The message was a retained message (replay of an old state).
    /// </summary>
    Retained,

    /// <summary>
    /// The rate limit was exceeded.
    /// </summary>
    RateLimited,

    /// <summary>
    /// The input is blocked until it returns to neutral after a stop.
    /// </summary>
    Blocked,

    /// <summary>
    /// Too many inputs are held at the same time.
    /// </summary>
    TooManyKeys,
}

/// <summary>
/// Result of <see cref="MqttControlParser.Parse"/>.
/// </summary>
/// <param name="Kind">What the message is.</param>
/// <param name="EventType">Button or axis (only for those kinds).</param>
/// <param name="Code">Validated input code (only for button/axis).</param>
/// <param name="Value">Button: exactly 1 or 0. Axis: -1..1 after clamping and snapping. Alive: 1 or 0.</param>
/// <param name="Rejection">Reason when <paramref name="Kind"/> is <see cref="MqttControlKind.Invalid"/>.</param>
/// <param name="HoldSeconds">Greater than zero for a hold message (<c>.../hold</c> topic): how long BC2 keeps the value (not yet clamped
/// to the maximum hold time). Zero for the plain forms.</param>
public readonly record struct MqttControlParse(
    MqttControlKind Kind,
    InputDeviceEventType EventType,
    string Code,
    float Value,
    MqttControlRejection Rejection,
    double HoldSeconds = 0)
{
    /// <summary>
    /// Whether this is a hold message.
    /// </summary>
    public bool IsHold => HoldSeconds > 0;

    /// <summary>
    /// A rejected message.
    /// </summary>
    public static MqttControlParse Reject(MqttControlRejection reason) => new(MqttControlKind.Invalid, default, string.Empty, 0f, reason);

    /// <summary>
    /// A command or heartbeat without a code.
    /// </summary>
    public static MqttControlParse Of(MqttControlKind kind, float value = 0f) => new(kind, default, string.Empty, value, MqttControlRejection.None);
}

/// <summary>
/// Validates control topics and payloads. Never throws; every deviation is a rejection with a reason.
/// </summary>
public static class MqttControlParser
{
    /// <summary>
    /// Longest accepted payload of a hold message (bytes).
    /// </summary>
    public const int MaxHoldPayloadBytes = 256;

    /// <summary>
    /// Parses one message.
    /// </summary>
    /// <param name="prefix">The topic prefix of the session (without trailing slash).</param>
    /// <param name="topic">Topic of the received message.</param>
    /// <param name="payload">Payload text of the received message.</param>
    public static MqttControlParse Parse(string prefix, string topic, string payload)
    {
        // everything must be below "<prefix>/"
        if (topic.Length <= prefix.Length + 1 || !topic.StartsWith(prefix, StringComparison.Ordinal) || topic[prefix.Length] != '/')
        {
            return MqttControlParse.Reject(MqttControlRejection.WrongPrefix);
        }

        var rest = topic.AsSpan(prefix.Length + 1);
        if (rest.SequenceEqual("cmd/stop_all"))
        {
            return MqttControlParse.Of(MqttControlKind.StopAll);
        }

        if (rest.SequenceEqual("cmd/refresh"))
        {
            return MqttControlParse.Of(MqttControlKind.Refresh);
        }

        return rest.StartsWith("input/", StringComparison.Ordinal)
            ? ParseInput(rest["input/".Length..].ToString(), payload)
            : MqttControlParse.Reject(MqttControlRejection.UnknownTopic);
    }

    // "<n>/button/<code>", "<n>/axis/<code>" or "<n>/alive"
    private static MqttControlParse ParseInput(string rest, string payload)
    {
        var parts = rest.Split('/');
        if (parts.Length == 0 || parts[0] != MqttControlOptions.ControllerNumber.ToString(CultureInfo.InvariantCulture))
        {
            return MqttControlParse.Reject(MqttControlRejection.WrongController);
        }

        if (parts.Length == 2 && parts[1] == "alive")
        {
            return ParseAlive(payload);
        }

        // "<n>/button/<code>/hold" and "<n>/axis/<code>/hold": the code cannot contain '/', so the form is unambiguous
        var isHold = parts.Length == 4 && parts[3] == "hold";
        if ((parts.Length != 3 && !isHold) || parts[1] is not ("button" or "axis"))
        {
            return MqttControlParse.Reject(MqttControlRejection.UnknownTopic);
        }

        if (!IsValidCode(parts[2]))
        {
            return MqttControlParse.Reject(MqttControlRejection.InvalidCode);
        }

        if (isHold)
        {
            return ParseHold(parts[1] == "button", parts[2], payload);
        }

        return parts[1] == "button" ? ParseButton(parts[2], payload) : ParseAxis(parts[2], payload);
    }

    // JSON {"value":0.8,"seconds":5}: "seconds" is required (finite, > 0), "value" is optional for buttons (default pressed).
    private static MqttControlParse ParseHold(bool isButton, string code, string payload)
    {
        if (Encoding.UTF8.GetByteCount(payload) > MaxHoldPayloadBytes)
        {
            return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
        }

        double? value = null;
        double? seconds = null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "value":
                        value = ReadNumber(property.Value, allowBoolean: isButton);
                        if (value is null)
                        {
                            return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
                        }

                        break;
                    case "seconds":
                        seconds = ReadNumber(property.Value, allowBoolean: false);
                        break;
                }
            }
        }
        catch (JsonException)
        {
            return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
        }

        if (seconds is not > 0)
        {
            return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
        }

        if (isButton)
        {
            var pressed = (value ?? 1) > InputDevices.BUTTON_PRESSED_THRESHOLD;
            return new MqttControlParse(MqttControlKind.Button, InputDeviceEventType.Button, code,
                pressed ? InputDevices.BUTTON_PRESSED : InputDevices.BUTTON_RELEASED, MqttControlRejection.None, seconds.Value);
        }

        if (value is null)
        {
            return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
        }

        var clamped = (float)Math.Clamp(value.Value, InputDevices.AXIS_MIN_VALUE, InputDevices.AXIS_MAX_VALUE);
        return new MqttControlParse(MqttControlKind.Axis, InputDeviceEventType.Axis, code,
            InputDevices.AdjustControllerValue(clamped), MqttControlRejection.None, seconds.Value);
    }

    // A finite JSON number (for buttons also true/false as 1/0); null for anything else.
    private static double? ReadNumber(JsonElement element, bool allowBoolean)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number when element.TryGetDouble(out var number) && double.IsFinite(number):
                return number;
            case JsonValueKind.True when allowBoolean:
                return 1;
            case JsonValueKind.False when allowBoolean:
                return 0;
            default:
                return null;
        }
    }

    /// <summary>
    /// Whether a text is a usable input code: 1-32 characters out of letters, digits, <c>_</c>, <c>.</c> and <c>-</c>
    /// (the codes of the gamepads and Lego controllers fit, for example "A.Plus").
    /// </summary>
    /// <param name="code">The code.</param>
    public static bool IsValidCode(string code)
    {
        if (code.Length is 0 or > MqttControlOptions.MaxCodeLength)
        {
            return false;
        }

        foreach (var c in code)
        {
            if (!(c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    // Words and numbers; the raised value is exactly 1 or 0 (PlayLogic threshold 0.5, mapping dialog threshold 0.05).
    private static MqttControlParse ParseButton(string code, string payload)
    {
        var text = payload.Trim();
        float value;
        if (IsOneOf(text, "1", "true", "on", "pressed", "down"))
        {
            value = InputDevices.BUTTON_PRESSED;
        }
        else if (IsOneOf(text, "0", "false", "off", "released", "up"))
        {
            value = InputDevices.BUTTON_RELEASED;
        }
        else if (TryParseFinite(text, out var number))
        {
            value = number > InputDevices.BUTTON_PRESSED_THRESHOLD ? InputDevices.BUTTON_PRESSED : InputDevices.BUTTON_RELEASED;
        }
        else
        {
            return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
        }

        return new MqttControlParse(MqttControlKind.Button, InputDeviceEventType.Button, code, value, MqttControlRejection.None);
    }

    // Decimal number with '.', finite, clamped to -1..1 and snapped like the physical gamepads do.
    private static MqttControlParse ParseAxis(string code, string payload)
    {
        if (!TryParseFinite(payload.Trim(), out var number))
        {
            return MqttControlParse.Reject(MqttControlRejection.InvalidValue);
        }

        var clamped = (float)Math.Clamp(number, InputDevices.AXIS_MIN_VALUE, InputDevices.AXIS_MAX_VALUE);
        var value = InputDevices.AdjustControllerValue(clamped);
        return new MqttControlParse(MqttControlKind.Axis, InputDeviceEventType.Axis, code, value, MqttControlRejection.None);
    }

    // "0"/"off" disarm, anything else (also an empty payload) is a beat.
    private static MqttControlParse ParseAlive(string payload)
        => MqttControlParse.Of(MqttControlKind.Alive, IsOneOf(payload.Trim(), "0", "off") ? 0f : 1f);

    private static bool IsOneOf(string text, params string[] words)
    {
        foreach (var word in words)
        {
            if (string.Equals(text, word, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // Invariant culture, no thousands separator (so "1,5" is invalid), NaN/Infinity/overflow rejected.
    private static bool TryParseFinite(string text, out double number)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
}
