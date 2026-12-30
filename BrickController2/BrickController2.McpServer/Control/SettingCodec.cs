// Conversion between device settings (NamedSetting) and the JSON values of the control tools.
using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrickController2.McpServer.Protocol;
using BrickController2.Settings;

namespace BrickController2.McpServer.Control;

/// <summary>
/// The kinds of settings the MCP tools can read and write. Anything else (for example a colour) is <see cref="Other"/>:
/// it is shown but never written.
/// </summary>
public enum SettingKind
{
    /// <summary>
    /// A switch (true/false).
    /// </summary>
    Bool,

    /// <summary>
    /// One member of an enum, addressed by its name.
    /// </summary>
    Enum,

    /// <summary>
    /// A <see cref="Percent"/> (0..100).
    /// </summary>
    Percent,

    /// <summary>
    /// A plain double without a known range.
    /// </summary>
    Double,

    /// <summary>
    /// A type the tools do not support.
    /// </summary>
    Other,
}

/// <summary>
/// Single place that knows how the types of <see cref="NamedSetting.Value"/> map to JSON. The display form of
/// <c>get_device</c> ("63%") is lossy, therefore the codec also offers an exact "raw" form that can be passed back
/// to <c>set_device_settings</c> and gives the bit-identical value (read, change, restore).
/// </summary>
public static class SettingCodec
{
    /// <summary>
    /// Detects the kind of a setting from the type of its current value.
    /// </summary>
    /// <param name="setting">The setting.</param>
    public static SettingKind KindOf(NamedSetting setting) => setting.Value switch
    {
        bool => SettingKind.Bool,
        Enum => SettingKind.Enum,
        Percent => SettingKind.Percent,
        double => SettingKind.Double,
        _ => SettingKind.Other,
    };

    /// <summary>
    /// Short lower-case name of a kind, as shown in the answers.
    /// </summary>
    /// <param name="kind">The kind.</param>
    public static string KindName(SettingKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>
    /// The names of the members of an enum setting, in declaration order.
    /// </summary>
    /// <param name="setting">An enum setting.</param>
    public static string[] Options(NamedSetting setting) => Enum.GetNames(setting.Value.GetType());

    /// <summary>
    /// The exact JSON value of a setting value (bool, enum member name or number), or null for unsupported types.
    /// Floats use their shortest round-trip text, so 62.5f is 62.5 and 62.3f is 62.3 (not 62.29999923706055).
    /// </summary>
    /// <param name="value">The stored value.</param>
    public static JsonNode? ToRaw(object? value) => value switch
    {
        bool b => JsonValue.Create(b),
        Enum e => JsonValue.Create(e.ToString()),
        Percent p => JsonValue.Create(ShortestDouble(p.Value)),
        double d => JsonValue.Create(d),
        _ => null,
    };

    /// <summary>
    /// A human readable form of a value ("63%", "true", the enum name, the number).
    /// </summary>
    /// <param name="value">The stored value.</param>
    public static string ToDisplay(object? value) => value switch
    {
        null => string.Empty,
        bool b => b ? "true" : "false",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>
    /// Converts the JSON value of a client into the exact stored type of the setting (strict, no coercion).
    /// </summary>
    /// <param name="setting">The setting that is addressed (its current value defines the type).</param>
    /// <param name="node">The JSON value of the client.</param>
    /// <returns>A boxed value of exactly the stored type.</returns>
    /// <exception cref="McpArgumentException">The value does not fit the setting.</exception>
    public static object Parse(NamedSetting setting, JsonNode? node) => KindOf(setting) switch
    {
        SettingKind.Bool => ParseBool(setting, node),
        SettingKind.Enum => ParseEnum(setting, node),
        SettingKind.Percent => ParsePercent(setting, node),
        SettingKind.Double => ParseDouble(setting, node),
        _ => throw new McpArgumentException($"Setting '{setting.Name}' has an unsupported type ({setting.Type.Name}) and cannot be changed."),
    };

    // 62.5f -> 62.5, 62.3f -> 62.3: the float's own shortest text parsed as double, so the JSON text is short and exact.
    private static double ShortestDouble(float value)
        => double.Parse(value.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static object ParseBool(NamedSetting setting, JsonNode? node)
        => node is JsonValue v && v.TryGetValue<bool>(out var b)
            ? b
            : throw new McpArgumentException($"Setting '{setting.Name}' needs true or false.");

    private static object ParseEnum(NamedSetting setting, JsonNode? node)
    {
        var names = Options(setting);
        var text = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        // Numbers (and numeric strings) are never accepted: the enum members are addressed by name only.
        var match = text is null ? null : names.FirstOrDefault(n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
        return match is null
            ? throw new McpArgumentException($"Setting '{setting.Name}' needs one of the names: {string.Join(", ", names)}.")
            : Enum.Parse(setting.Value.GetType(), match);
    }

    private static object ParsePercent(NamedSetting setting, JsonNode? node)
    {
        var number = RequireNumber(setting, node);

        // The Percent constructor clamps silently; the tool rejects instead so a typo never becomes 100%.
        return number is < Percent.MinValue or > Percent.MaxValue
            ? throw new McpArgumentException($"Setting '{setting.Name}' needs a number from 0 to 100 (got {number.ToString("R", CultureInfo.InvariantCulture)}).")
            : new Percent(ExactFloat(node!, number));
    }

    private static object ParseDouble(NamedSetting setting, JsonNode? node) => RequireNumber(setting, node);

    // A finite JSON number as double.
    private static double RequireNumber(NamedSetting setting, JsonNode? node)
        => node is JsonValue v && TryGetDouble(v, out var d) && double.IsFinite(d)
            ? d
            : throw new McpArgumentException($"Setting '{setting.Name}' needs a finite number.");

    private static bool TryGetDouble(JsonValue value, out double d)
    {
        if (value.TryGetValue(out d))
        {
            return true;
        }

        if (value.TryGetValue<long>(out var l))
        {
            d = l;
            return true;
        }

        return false;
    }

    // Text that came from the client is converted to float directly (no double rounding step in between).
    private static float ExactFloat(JsonNode node, double fallback)
        => node is JsonValue v && v.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetSingle(out var f) && float.IsFinite(f)
            ? f
            : (float)fallback;
}
