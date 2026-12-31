// StickEsptoolOutput: reads what esptool printed (chip, MAC, flash size, write progress, deprecation notes).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// What the pre-check of esptool found out about the connected chip.
/// </summary>
/// <param name="Chip">Chip name as esptool prints it (for example <c>ESP32-S3</c>), null when no chip line was found.</param>
/// <param name="Mac">MAC in upper case with colons, null when none was found.</param>
/// <param name="FlashBytes">Detected flash size in bytes, 0 when none was found.</param>
public sealed record StickChipInfo(string? Chip, string? Mac, long FlashBytes)
{
    /// <summary>
    /// True when the chip is an ESP32-S3 (the only chip the stick firmware runs on).
    /// </summary>
    public bool IsEsp32S3 => Chip is not null && Chip.StartsWith("ESP32-S3", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Pure parsers for the text of esptool 4 and 5. They only read; the exit code of esptool decides whether a step worked.
/// </summary>
public static class StickEsptoolOutput
{
    private static readonly Regex ChipLine = new(@"^\s*Chip(?: type| is)\s*:?\s*(ESP32[-\w]*)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex MacLine = new(@"^\s*MAC:\s*((?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2})", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FlashLine = new(@"Detected flash size:\s*(\d+)\s*(MB|KB)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex WrongChip = new(@"This chip is (ESP32[-\w]*) not ESP32-S3|Wrong --chip argument", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Progress = new(@"Writing at 0x[0-9a-fA-F]+.*?(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads chip, MAC and flash size from the lines of a <c>flash-id</c> run.
    /// </summary>
    /// <param name="lines">The output lines.</param>
    public static StickChipInfo ParseChipInfo(IEnumerable<string> lines)
    {
        string? chip = null;
        string? mac = null;
        long flash = 0;
        foreach (var line in lines)
        {
            if (chip is null && ChipLine.Match(line) is { Success: true } chipMatch)
            {
                chip = chipMatch.Groups[1].Value.ToUpperInvariant();
            }
            else if (mac is null && MacLine.Match(line) is { Success: true } macMatch)
            {
                mac = macMatch.Groups[1].Value.ToUpperInvariant();
            }
            else if (flash == 0 && FlashLine.Match(line) is { Success: true } flashMatch)
            {
                var amount = long.Parse(flashMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                flash = amount * (flashMatch.Groups[2].Value.Equals("MB", StringComparison.OrdinalIgnoreCase) ? 1024 * 1024 : 1024);
            }
        }

        return new StickChipInfo(chip, mac, flash);
    }

    /// <summary>
    /// Finds the chip name esptool complains about when <c>--chip esp32s3</c> does not match the connected chip.
    /// </summary>
    /// <param name="lines">The output lines.</param>
    /// <returns>The name of the other chip (or <c>unknown</c> when esptool only said the argument is wrong); null when there is no such complaint.</returns>
    public static string? FindWrongChip(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (WrongChip.Match(line) is { Success: true } match)
            {
                return match.Groups[1].Success ? match.Groups[1].Value.ToUpperInvariant() : "unknown";
            }
        }

        return null;
    }

    /// <summary>
    /// True when esptool failed to reach the bootloader of the chip (no serial data, wrong boot mode, bad packet header): a transient
    /// problem that a new attempt often solves, in contrast to a wrong chip.
    /// </summary>
    /// <param name="lines">The output lines.</param>
    public static bool IsConnectFailure(IEnumerable<string> lines) => lines.Any(line =>
        line.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase)
        || line.Contains("No serial data received", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Wrong boot mode", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Timed out waiting for packet header", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Invalid head of packet", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True once esptool began to erase or write the flash (from then on the chip may be half written and nothing is repeated).
    /// </summary>
    /// <param name="lines">The output lines.</param>
    public static bool WritingStarted(IEnumerable<string> lines) => lines.Any(line =>
        line.Contains("Writing at", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Erasing", StringComparison.OrdinalIgnoreCase)
        // esptool erases inside the begin command, after these two lines and before the first "Writing at"
        || line.Contains("Flash will be erased", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Compressed ", StringComparison.Ordinal)
        || line.Contains("Wrote ", StringComparison.Ordinal));

    /// <summary>
    /// Reads the progress of a write from one line.
    /// </summary>
    /// <param name="line">One output line.</param>
    /// <returns>Percent 0..100, or null when the line is not a progress line.</returns>
    public static int? ParseProgress(string line)
    {
        var match = Progress.Match(line);
        if (!match.Success)
        {
            return null;
        }

        var value = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return value is >= 0 and <= 100 ? (int)Math.Round(value, MidpointRounding.AwayFromZero) : null;
    }

    /// <summary>
    /// True for the notes esptool 5 prints for the underscore spelling; they are harmless and the exit code is what counts.
    /// </summary>
    /// <param name="line">One output line.</param>
    public static bool IsDeprecationNote(string line) => line.Contains("deprecated", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// All lines that are not deprecation notes.
    /// </summary>
    /// <param name="lines">The output lines.</param>
    public static IReadOnlyList<string> WithoutDeprecationNotes(IEnumerable<string> lines) => lines.Where(l => !IsDeprecationNote(l)).ToList();
}
