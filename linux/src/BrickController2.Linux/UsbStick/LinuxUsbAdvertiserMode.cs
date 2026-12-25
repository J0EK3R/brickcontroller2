// LinuxUsbAdvertiserMode: how the Linux host uses the USB advertiser stick (Off, Auto, Only).
using System;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// The setting <c>UsbAdvertiser</c> of the Linux host. It decides where a NEW advertising device gets its advertiser; a device
/// that already exists keeps what it was given (no live switching).
/// </summary>
public enum LinuxUsbAdvertiserMode
{
    /// <summary>
    /// The stick is not used and no serial port is opened (the default; the host behaves as without the stick feature).
    /// </summary>
    Off,

    /// <summary>
    /// Use the stick when one is connected and has a free set, otherwise the kernel advertiser.
    /// </summary>
    Auto,

    /// <summary>
    /// Never use the kernel advertiser. Without a connected stick (or with all sets in use) a new device gets no advertiser.
    /// </summary>
    Only,
}

/// <summary>
/// Text conversion of <see cref="LinuxUsbAdvertiserMode"/> (preference value, MCP argument, web setting).
/// </summary>
public static class LinuxUsbAdvertiserModes
{
    /// <summary>
    /// Name of the preference that stores the mode.
    /// </summary>
    public const string PreferenceKey = "UsbAdvertiser";

    /// <summary>
    /// Lower case name used by the MCP tools and the status output.
    /// </summary>
    public static string ToText(this LinuxUsbAdvertiserMode mode) => mode.ToString().ToLowerInvariant();

    /// <summary>
    /// Parses a mode name (case-insensitive); returns false for anything that is not one of the three names.
    /// </summary>
    public static bool TryParse(string? text, out LinuxUsbAdvertiserMode mode)
    {
        if (text is not null && Enum.TryParse<LinuxUsbAdvertiserMode>(text.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            mode = parsed;
            return true;
        }

        mode = LinuxUsbAdvertiserMode.Off;
        return false;
    }
}
