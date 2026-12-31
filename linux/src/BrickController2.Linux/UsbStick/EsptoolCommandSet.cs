// EsptoolCommandSet: builds the esptool command lines in the spelling of the installed esptool (v4 underscores, v5 hyphens).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// How an esptool spells its commands and option values.
/// </summary>
public enum EsptoolDialect
{
    /// <summary>
    /// <c>write_flash</c>, <c>default_reset</c>: esptool 4.x (and 5.x, which still accepts it with a deprecation warning).
    /// </summary>
    Underscore,

    /// <summary>
    /// <c>write-flash</c>, <c>default-reset</c>: esptool 5.x, the only spelling that is not deprecated there.
    /// </summary>
    Hyphen,
}

/// <summary>
/// The command lines the flasher needs, as exact argument lists (no shell is involved). esptool 5 renamed its commands and option
/// values from underscores to hyphens and marks the old spelling deprecated, esptool 4 up to 4.7 knows only the underscores. The
/// dialect is chosen from the output of <c>esptool version</c>; when that cannot be read the underscores are used, which every
/// esptool accepts. <c>--flash-size</c> is never passed: the merged image header already holds the flash size.
/// </summary>
public sealed class EsptoolCommandSet
{
    private static readonly Regex VersionToken = new(@"v(\d+)\.(\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private EsptoolCommandSet(EsptoolDialect dialect, string? version)
    {
        Dialect = dialect;
        Version = version;
    }

    /// <summary>
    /// The spelling in use.
    /// </summary>
    public EsptoolDialect Dialect { get; }

    /// <summary>
    /// Version text such as <c>5.7</c>, or null when the version could not be read.
    /// </summary>
    public string? Version { get; }

    /// <summary>
    /// The arguments of <c>esptool version</c> (the same word in both dialects).
    /// </summary>
    public static IReadOnlyList<string> VersionArguments { get; } = ["version"];

    /// <summary>
    /// Chooses the dialect from the output of <c>esptool version</c>: the first token like <c>v5.7.0</c> decides (version 5 and
    /// newer: hyphens). Output without such a token gives the underscore dialect.
    /// </summary>
    /// <param name="versionOutput">All lines esptool printed for <c>version</c>.</param>
    public static EsptoolCommandSet FromVersionOutput(string? versionOutput)
    {
        var match = versionOutput is null ? Match.Empty : VersionToken.Match(versionOutput);
        if (!match.Success)
        {
            return new EsptoolCommandSet(EsptoolDialect.Underscore, null);
        }

        var major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return new EsptoolCommandSet(major >= 5 ? EsptoolDialect.Hyphen : EsptoolDialect.Underscore, $"{match.Groups[1].Value}.{match.Groups[2].Value}");
    }

    /// <summary>
    /// A command set with a fixed dialect (tests and fallbacks).
    /// </summary>
    /// <param name="dialect">The dialect.</param>
    public static EsptoolCommandSet Of(EsptoolDialect dialect) => new(dialect, null);

    /// <summary>
    /// The read only pre-check: connects (default reset), prints chip, MAC and flash size, and leaves the chip alone afterwards.
    /// </summary>
    /// <param name="chip">Chip passed to <c>--chip</c>; esptool aborts when the connected chip is another one.</param>
    /// <param name="port">Serial device.</param>
    /// <param name="baud">Baud rate.</param>
    public IReadOnlyList<string> FlashId(string chip, string port, int baud) =>
        ["--chip", chip, "--port", port, "--baud", Number(baud), "--before", Word("default_reset"), "--after", Word("no_reset"), Word("flash_id")];

    /// <summary>
    /// The write: reset into the bootloader, write the image at the address, reset into the new firmware.
    /// </summary>
    /// <param name="chip">Chip passed to <c>--chip</c>.</param>
    /// <param name="port">Serial device.</param>
    /// <param name="baud">Baud rate.</param>
    /// <param name="address">Flash address as hex.</param>
    /// <param name="imagePath">The image file.</param>
    public IReadOnlyList<string> WriteFlash(string chip, string port, int baud, string address, string imagePath) =>
        ["--chip", chip, "--port", port, "--baud", Number(baud), "--before", Word("default_reset"), "--after", Word("hard_reset"), Word("write_flash"), address, imagePath];

    /// <summary>
    /// Merges the parts of a build into one image (used by the bundle script; documented here so both spellings are pinned by tests).
    /// </summary>
    /// <param name="chip">Chip.</param>
    /// <param name="output">Output file.</param>
    /// <param name="parts">Pairs of address and file in the order of the flash arguments file.</param>
    public IReadOnlyList<string> MergeBin(string chip, string output, IReadOnlyList<string> parts)
    {
        var arguments = new List<string> { "--chip", chip, Word("merge_bin"), "-o", output };
        arguments.AddRange(parts);
        return arguments;
    }

    private string Word(string underscoreName) => Dialect == EsptoolDialect.Hyphen ? underscoreName.Replace('_', '-') : underscoreName;

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
