// SettingsForm: the editable state of a list of NamedSetting values (device settings page), independent of Razor.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BrickController2.Settings;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Web.Services;

/// <summary>
/// The value kinds the settings editor can render (the same set as the app: bool, enum, double, percent, RGB colour).
/// </summary>
public enum SettingKind
{
    /// <summary>
    /// A switch.
    /// </summary>
    Bool,

    /// <summary>
    /// A drop down of the enum values.
    /// </summary>
    Enum,

    /// <summary>
    /// A number.
    /// </summary>
    Double,

    /// <summary>
    /// A slider 0..100.
    /// </summary>
    Percent,

    /// <summary>
    /// A colour picker.
    /// </summary>
    Color,
}

/// <summary>
/// One editable setting: the original value (for change detection), the current value and the default.
/// </summary>
public sealed class SettingField
{
    private readonly NamedSetting _setting;

    /// <summary>
    /// Creates the field from a setting (the setting itself is not modified).
    /// </summary>
    /// <param name="setting">The setting to edit.</param>
    /// <param name="label">Translated label.</param>
    public SettingField(NamedSetting setting, string label)
    {
        _setting = setting;
        Label = label;
        Original = setting.Value;
        Current = setting.Value;
        Kind = KindOf(setting);
    }

    /// <summary>
    /// Translated label.
    /// </summary>
    public string Label { get; }

    /// <summary>
    /// The name of the setting (unique key).
    /// </summary>
    public string Name => _setting.Name;

    /// <summary>
    /// The value kind.
    /// </summary>
    public SettingKind Kind { get; }

    /// <summary>
    /// Value when the page was opened.
    /// </summary>
    public object Original { get; }

    /// <summary>
    /// Value as edited now.
    /// </summary>
    public object Current { get; set; }

    /// <summary>
    /// Default value of the setting.
    /// </summary>
    public object Default => _setting.DefaultValue;

    /// <summary>
    /// True when the edited value differs from the original.
    /// </summary>
    public bool HasChanged => !Equals(Original, Current);

    /// <summary>
    /// True when the edited value differs from the default.
    /// </summary>
    public bool HasNonDefaultValue => !Equals(Default, Current);

    /// <summary>
    /// The setting with the edited value (a copy, so the device's own list is only touched by saving).
    /// </summary>
    public NamedSetting ToSetting() => _setting with { Value = Current };

    /// <summary>
    /// Determines the editor kind of a setting.
    /// </summary>
    /// <exception cref="InvalidOperationException">For value types the app does not support either.</exception>
    public static SettingKind KindOf(NamedSetting setting) => setting switch
    {
        { IsBoolType: true } => SettingKind.Bool,
        { IsEnumType: true } => SettingKind.Enum,
        { IsDoubleType: true } => SettingKind.Double,
        { IsPercentType: true } => SettingKind.Percent,
        _ when setting.Type == typeof(RgbColor) => SettingKind.Color,
        _ => throw new InvalidOperationException($"The setting type {setting.Type} is not supported."),
    };

    /// <summary>
    /// Colour as <c>#rrggbb</c> for an HTML colour input.
    /// </summary>
    public static string ToHex(RgbColor color)
        => "#" + Channel(color.R).ToString("x2", CultureInfo.InvariantCulture) + Channel(color.G).ToString("x2", CultureInfo.InvariantCulture) + Channel(color.B).ToString("x2", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses <c>#rrggbb</c> from an HTML colour input.
    /// </summary>
    /// <returns>The colour, or null when the text is not a valid hex colour.</returns>
    public static RgbColor? FromHex(string? hex)
        => hex is { Length: 7 } && hex[0] == '#' && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? new RgbColor(value) : null;

    private static int Channel(float value) => (int)Math.Round(Math.Clamp(value, 0f, 1f) * 255f);
}

/// <summary>
/// Settings that share a group name (the app shows them under one header).
/// </summary>
/// <param name="Title">Translated header; empty for the default group.</param>
/// <param name="Fields">The settings of the group, ordered by name.</param>
public sealed record SettingGroup(string Title, IReadOnlyList<SettingField> Fields);

/// <summary>
/// A whole settings page: groups, change detection and "reset to defaults".
/// </summary>
public sealed class SettingsForm
{
    /// <summary>
    /// Builds the form from the settings of a device.
    /// </summary>
    /// <param name="settings">The current settings of the device.</param>
    /// <param name="translation">Translates names and group titles (unknown keys stay as they are).</param>
    public SettingsForm(IEnumerable<NamedSetting> settings, ITranslationService translation)
    {
        Groups = settings
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .GroupBy(s => s.Group ?? string.Empty)
            .Select(g => new SettingGroup(
                string.IsNullOrEmpty(g.Key) ? string.Empty : translation.Translate(g.Key),
                g.Select(s => new SettingField(s, translation.Translate(s.Name))).ToList()))
            .ToList();
    }

    /// <summary>
    /// The groups in display order.
    /// </summary>
    public IReadOnlyList<SettingGroup> Groups { get; }

    /// <summary>
    /// All fields of all groups.
    /// </summary>
    public IEnumerable<SettingField> Fields => Groups.SelectMany(g => g.Fields);

    /// <summary>
    /// True when at least one value was changed.
    /// </summary>
    public bool HasChanges => Fields.Any(f => f.HasChanged);

    /// <summary>
    /// True when at least one value differs from its default.
    /// </summary>
    public bool HasNonDefaultValue => Fields.Any(f => f.HasNonDefaultValue);

    /// <summary>
    /// The settings that were changed (to be saved).
    /// </summary>
    public IReadOnlyList<NamedSetting> ChangedSettings() => Fields.Where(f => f.HasChanged).Select(f => f.ToSetting()).ToList();

    /// <summary>
    /// Sets every field back to its default value.
    /// </summary>
    public void ResetToDefaults()
    {
        foreach (var field in Fields)
        {
            field.Current = field.Default;
        }
    }
}
