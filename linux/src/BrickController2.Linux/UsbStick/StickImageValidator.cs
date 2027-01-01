// StickImageValidator: checks a firmware image before anything is written to a stick (size, SHA-256, ESP image header, BC2 app descriptor).
using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// What the validator found out about an image.
/// </summary>
/// <param name="Length">Size in bytes.</param>
/// <param name="Sha256">SHA-256 as lower case hex.</param>
/// <param name="FlashBytes">Flash size the image header declares, in bytes.</param>
/// <param name="ProjectName">Project name of the app descriptor of the application, null when the image has none.</param>
/// <param name="BuildVersion">Version text of that descriptor (a git describe text or a bare commit hash), null when none.</param>
public sealed record StickImageInfo(int Length, string Sha256, long FlashBytes, string? ProjectName, string? BuildVersion)
{
    /// <summary>
    /// True when the descriptor names the BC2 stick firmware.
    /// </summary>
    public bool IsBc2Image => string.Equals(ProjectName, StickImageValidator.Bc2ProjectName, StringComparison.Ordinal);

    /// <summary>
    /// The build version as a semantic version when it is a plain <c>x.y.z</c> (an optional leading <c>v</c>); a build text such as
    /// <c>v0.1.0-21-g4342d39</c> is not a version of a release and gives null.
    /// </summary>
    public Version? ReleaseVersion => StickVersions.TryParse(BuildVersion);
}

/// <summary>
/// Pure checks of a firmware image for the ESP32-S3 stick. Every source (bundled, release, own file) goes through here before a write.
/// </summary>
public static class StickImageValidator
{
    /// <summary>
    /// Largest image accepted.
    /// </summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Project name in the app descriptor of the BC2 stick firmware.
    /// </summary>
    public const string Bc2ProjectName = "bc2-usb-advertiser";

    private const byte EspImageMagic = 0xE9;
    private const int ChipIdOffset = 12;
    private const ushort ChipIdEsp32S3 = 0x0009;
    private const int HeaderLength = 24;
    private const uint AppDescriptorMagic = 0xABCD5432;
    private const int DescriptorVersionOffset = 16;
    private const int DescriptorProjectOffset = 48;
    private const int DescriptorFieldLength = 32;
    private const int DescriptorSearchLimit = 1024 * 1024; // the application starts at 0x10000 of a merged image, far below this

    /// <summary>
    /// Checks size, checksum and header of a merged image that is written at 0x0.
    /// </summary>
    /// <param name="image">The image.</param>
    /// <param name="expectedSha256">Expected SHA-256 as hex (any case), or null when the caller has no value.</param>
    /// <returns>What the image says about itself.</returns>
    /// <exception cref="StickToolException">invalid_image or sha_mismatch.</exception>
    public static StickImageInfo Inspect(byte[] image, string? expectedSha256)
    {
        if (image.Length is 0 or > MaxBytes)
        {
            throw new StickToolException("invalid_image", $"The image must have between 1 byte and {MaxBytes / 1024 / 1024} MB.");
        }

        var sha = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();
        if (expectedSha256 is not null && !string.Equals(sha, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StickToolException("sha_mismatch", "The SHA-256 of the image does not match.");
        }

        if (image.Length < HeaderLength || image[0] != EspImageMagic)
        {
            throw new StickToolException("invalid_image", "An image for address 0x0 must be a merged ESP image (it starts with 0xE9).");
        }

        var chip = (ushort)(image[ChipIdOffset] | (image[ChipIdOffset + 1] << 8));
        if (chip != ChipIdEsp32S3)
        {
            throw new StickToolException("not_esp32s3", $"The image is built for another chip (id 0x{chip:X4}); the stick firmware needs an ESP32-S3.");
        }

        var (project, version) = FindBc2Descriptor(image);
        return new StickImageInfo(image.Length, sha, FlashBytesOf(image[3]), project, version);
    }

    /// <summary>
    /// Refuses an image that does not fit into the flash of the target.
    /// </summary>
    /// <param name="info">Result of <see cref="Inspect"/>.</param>
    /// <param name="targetFlashBytes">Flash size esptool detected; 0 means unknown and is refused.</param>
    /// <exception cref="StickToolException">flash_too_small.</exception>
    public static void CheckFits(StickImageInfo info, long targetFlashBytes)
    {
        if (targetFlashBytes <= 0 || info.FlashBytes > targetFlashBytes || info.Length > targetFlashBytes)
        {
            throw new StickToolException("flash_too_small",
                $"The image needs {info.FlashBytes / 1024 / 1024} MB of flash, the stick reports {targetFlashBytes / 1024 / 1024} MB.");
        }
    }

    /// <summary>
    /// Flash size from the upper nibble of header byte 3 (0 = 1 MB, doubling per step).
    /// </summary>
    private static long FlashBytesOf(byte sizeAndFrequency) => (1L << (sizeAndFrequency >> 4)) * 1024 * 1024;

    /// <summary>
    /// Scans the start of the image for app descriptors and returns the one of the BC2 application; a descriptor of the bootloader
    /// (another project name) is skipped. Without a BC2 descriptor the first foreign one is returned, or nothing.
    /// </summary>
    private static (string? Project, string? Version) FindBc2Descriptor(byte[] image)
    {
        (string? Project, string? Version) foreign = (null, null);
        var limit = Math.Min(image.Length, DescriptorSearchLimit) - (DescriptorProjectOffset + DescriptorFieldLength);
        for (var i = HeaderLength; i < limit; i += 4)
        {
            if (BitConverter.ToUInt32(image, i) != AppDescriptorMagic)
            {
                continue;
            }

            var project = ReadText(image, i + DescriptorProjectOffset);
            var version = ReadText(image, i + DescriptorVersionOffset);
            if (string.Equals(project, Bc2ProjectName, StringComparison.Ordinal))
            {
                return (project, version);
            }

            foreign = foreign.Project is null ? (project, version) : foreign;
        }

        return foreign;
    }

    /// <summary>
    /// A zero terminated ASCII field of the descriptor; null when it is empty or not printable.
    /// </summary>
    private static string? ReadText(byte[] image, int offset)
    {
        var length = Array.IndexOf(image, (byte)0, offset, DescriptorFieldLength);
        length = length < 0 ? DescriptorFieldLength : length - offset;
        var text = Encoding.ASCII.GetString(image, offset, length);
        return text.Length > 0 && Regex.IsMatch(text, "^[\\x20-\\x7E]+$") ? text : null;
    }
}

/// <summary>
/// Parsing and comparing of the plain <c>x.y.z</c> versions of the stick firmware.
/// </summary>
public static class StickVersions
{
    private static readonly Regex Plain = new(@"^v?(\d+)\.(\d+)\.(\d+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Parses <c>0.4.0</c> or <c>v0.4.0</c>; anything else (build texts such as a git description or a hash, empty text) gives null.
    /// </summary>
    /// <param name="text">The text.</param>
    public static Version? TryParse(string? text)
    {
        var match = text is null ? Match.Empty : Plain.Match(text.Trim());
        return match.Success
            ? new Version(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture))
            : null;
    }
}
