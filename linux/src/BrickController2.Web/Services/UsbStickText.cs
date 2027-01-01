// UsbStickText: the one-line description of the USB advertiser stick for the settings row and the status page.
using System;
using System.Linq;
using BrickController2.Linux.UsbStick;
using Microsoft.Extensions.Localization;
using BrickController2.Web.Resources;

namespace BrickController2.Web.Services;

/// <summary>
/// Turns a <see cref="StickStatusSnapshot"/> into a sentence in the language of the caller (the culture of the request).
/// </summary>
public static class UsbStickText
{
    /// <summary>
    /// The status line, for example "USB stick connected: firmware 0.2.2 on /dev/ttyACM1 (3 of 16 sets in use)".
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="status">What the stick service reports.</param>
    public static string Describe(IStringLocalizer<Strings> L, StickStatusSnapshot status)
    {
        if (status.Mode == LinuxUsbAdvertiserMode.Off)
        {
            return L["Not used: the kernel advertiser is used"];
        }

        var required = status.Mode == LinuxUsbAdvertiserMode.Only;
        return status.State switch
        {
            "connected" when status.Full => L["No free advertising slot on the stick ({0} of {1} in use)", status.SetsInUse, status.SetsTotal],
            "connected" => L["Stick connected: firmware {0} on {1} ({2} of {3} sets in use)",
                status.Firmware ?? "?", status.Port ?? "?", status.Sets.Count, UsableSets(status.Capabilities)],
            "lost" => L["Stick connection lost, trying to reconnect"],
            "incompatible" => L["The stick speaks an incompatible protocol version"],
            _ => required ? L["Stick required but not found"] : L["No stick found (using the kernel advertiser)"],
        };
    }

    // Sets the host may use (virtual sets of a 1.3 stick); capabilities built without the field fall back to the plain set count.
    private static int UsableSets(StickCapabilities? capabilities) =>
        capabilities is null ? 0 : capabilities.UsableSets > 0 ? capabilities.UsableSets : capabilities.MaxSets;

    /// <summary>
    /// Name of a mode for the value of the settings row.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="off">The translated word for "off" of the core texts.</param>
    public static string ModeName(IStringLocalizer<Strings> L, LinuxUsbAdvertiserMode mode, string off) => mode switch
    {
        LinuxUsbAdvertiserMode.Auto => L["Automatic: stick if present"],
        LinuxUsbAdvertiserMode.Only => L["Stick only"],
        _ => off,
    };

    /// <summary>
    /// What is known about one stick, in one line.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="stick">The stick.</param>
    public static string StickState(IStringLocalizer<Strings> L, StickCandidateInfo stick, LinuxUsbAdvertiserMode mode = LinuxUsbAdvertiserMode.Auto) => stick.State switch
    {
        // with the USB advertiser off the host holds the stick open but does not advertise through it
        StickCandidateState.InUse when mode == LinuxUsbAdvertiserMode.Off => L["BC2 firmware {0} (protocol {1})", stick.Firmware ?? "?", stick.Protocol ?? "?"],
        StickCandidateState.InUse => L["In use for advertising: firmware {0}", stick.Firmware ?? "?"],
        StickCandidateState.Bc2Firmware => L["BC2 firmware {0} (protocol {1})", stick.Firmware ?? "?", stick.Protocol ?? "?"],
        StickCandidateState.Incompatible => L["BC2 firmware with an incompatible protocol version"],
        StickCandidateState.NoAnswer => L["No BC2 firmware (the stick does not answer)"],
        StickCandidateState.Busy => L["The port is held by another program"],
        StickCandidateState.Flashing => L["Being flashed"],
        _ => L["Not checked yet"],
    };

    /// <summary>
    /// The hint about how the stick for advertising is chosen; null when there is nothing to say (no stick, or one stick).
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="status">What the stick service reports.</param>
    public static string? ChoiceHint(IStringLocalizer<Strings> L, StickStatusSnapshot status)
    {
        var parts = new[] { FullHint(L, status), KernelHint(L, status), ChoiceOnlyHint(L, status) };
        var text = string.Join(" ", parts.Where(part => part is not null));
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// What a full stick means for the devices that find no set: with Auto they use the kernel advertiser, with Only they cannot
    /// connect. Null while the stick has a free set or the mode is Off.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="status">What the stick service reports.</param>
    public static string? FullHint(IStringLocalizer<Strings> L, StickStatusSnapshot status) => !status.Full || status.Mode == LinuxUsbAdvertiserMode.Off
        ? null
        : status.Mode == LinuxUsbAdvertiserMode.Only
            ? L["All sets of the stick are in use: further devices cannot connect."]
            : L["All sets of the stick are in use: further devices use the kernel advertiser."];

    /// <summary>
    /// The reason to show with a failed connect: every set of the stick was in use and the device found no other advertiser. Null
    /// when the stick was not the cause. The English wording is the constant of <see cref="StickConnectAttempt"/> (also used by
    /// the MCP error); it is the key of the localised text.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="refusal">What the connect attempt observed.</param>
    public static string? ConnectFailureReason(IStringLocalizer<Strings> L, StickRefusal refusal) => refusal switch
    {
        StickRefusal.NoFreeSetOnly => L[StickConnectAttempt.NoFreeSetOnlyText],
        StickRefusal.NoFreeSetNoFallback => L[StickConnectAttempt.NoFreeSetNoFallbackText],
        _ => null,
    };

    /// <summary>
    /// The text of a failed manual connect: the generic message, or the stick reason instead of the generic hint when the stick
    /// was the cause (the device being off or out of range is not what the user has to check then).
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="generic">The generic message, used when the stick was not the cause.</param>
    /// <param name="outcome">What the connect returned.</param>
    public static string ConnectError(IStringLocalizer<Strings> L, string generic, ManualConnectResult outcome)
        => ConnectFailureReason(L, outcome.StickRefusal) is { } reason ? L["Could not connect ({0}).", outcome.Result] + " " + reason : generic;

    /// <summary>
    /// How many advertisers run on the kernel advertiser right now (outside the sets of the stick). Null when none does or the
    /// mode is Off (then the kernel is the normal case).
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="status">What the stick service reports.</param>
    public static string? KernelHint(IStringLocalizer<Strings> L, StickStatusSnapshot status) => status.KernelAdvertisers == 0 || status.Mode == LinuxUsbAdvertiserMode.Off
        ? null
        : L["{0} advertiser(s) run on the kernel advertiser, not on the stick. A device uses the stick when it is connected again and a set is free.", status.KernelAdvertisers];

    private static string? ChoiceOnlyHint(IStringLocalizer<Strings> L, StickStatusSnapshot status) => status.Mode == LinuxUsbAdvertiserMode.Off ? OffHint(L, status) : status.Choice switch
    {
        StickChoice.Pinned => L["BC2 advertises through the chosen stick {0}.", status.PreferredId ?? "?"],
        StickChoice.PinnedMissing => L["The chosen stick {0} is not plugged in: BC2 uses no stick.", status.PreferredId ?? "?"],
        StickChoice.AutomaticMultiple => L["{0} sticks are plugged in and none is chosen: BC2 uses the one with the lowest MAC address ({1}). Choose one with \"Use for advertising\".",
            status.Candidates.Count, status.ChosenId ?? "?"],
        _ => null,
    };

    /// <summary>
    /// The hint while the USB advertiser is off: a chosen stick is remembered, but nothing advertises through it.
    /// </summary>
    private static string? OffHint(IStringLocalizer<Strings> L, StickStatusSnapshot status) => status.Choice switch
    {
        StickChoice.Pinned or StickChoice.PinnedMissing => L["The stick {0} is chosen, but the USB advertiser is off: BC2 does not advertise through a stick.", status.PreferredId ?? "?"],
        _ => status.Candidates.Count == 0 ? null : L["The USB advertiser is off: BC2 does not advertise through a stick."],
    };

    /// <summary>
    /// The step of a flash job.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="phase">The phase.</param>
    public static string Phase(IStringLocalizer<Strings> L, StickFlashPhase phase) => phase switch
    {
        StickFlashPhase.Resolving => L["Looking up the stick"],
        StickFlashPhase.Prechecking => L["Checking chip, MAC address and flash size"],
        StickFlashPhase.Writing => L["Writing the image"],
        StickFlashPhase.Waiting => L["Waiting for the stick to come back"],
        StickFlashPhase.Verifying => L["Asking the stick for its firmware"],
        StickFlashPhase.Done => L["Done"],
        _ => L["Failed"],
    };

    /// <summary>
    /// Where an image comes from.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="origin">The origin.</param>
    public static string Origin(IStringLocalizer<Strings> L, StickImageOrigin origin) => origin switch
    {
        StickImageOrigin.Bundled => L["Bundled image"],
        StickImageOrigin.Release => L["Newest release"],
        _ => L["Own file"],
    };

    /// <summary>
    /// The version of an image for the screen. An image built from a release tag carries its plain <c>x.y.z</c> (shown without a leading "v").
    /// Any other image only carries the text of the build (a git description such as <c>v0.1.0-21-g4342d39</c> or just a commit hash such as
    /// <c>8e1e742</c>, which is what the official release image has), never the firmware version itself, so that text is shown as the
    /// build and nothing is guessed.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="origin">Where the image comes from; the version of a bundled image and of a release is already a plain version.</param>
    /// <param name="version">Version text of the image (the build version of its app descriptor for an own file), null when unknown.</param>
    public static string ImageVersion(IStringLocalizer<Strings> L, StickImageOrigin origin, string? version)
    {
        if (string.IsNullOrEmpty(version))
        {
            return origin == StickImageOrigin.File ? "?" : string.Empty;
        }

        if (origin != StickImageOrigin.File)
        {
            return version;
        }

        return StickVersions.TryParse(version) is { } plain
            ? plain.ToString(3)
            : L["firmware build {0} (the image does not contain the version number)", version];
    }

    /// <summary>
    /// A readable sentence for an error code of the flasher; the message of the exception itself (English) when the code has no text.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="code">Stable error code.</param>
    /// <param name="message">The English message.</param>
    public static string Error(IStringLocalizer<Strings> L, string code, string message) => code switch
    {
        "esptool_missing" => L["esptool is not installed. Install the stick tools with install-linux.sh --with-stick-tools."],
        "sets_in_use" => L["Devices advertise through this stick: disconnect them first."],
        "flash_busy" => L["Another firmware job is still running."],
        "target_not_found" => L["The stick is not plugged in (any more)."],
        "target_ambiguous" => L["More than one stick is plugged in: choose the stick to flash."],
        "target_no_mac" => L["This stick reports no MAC address, so it cannot be told apart safely and is not flashed."],
        "stick_busy" => L["The port of the stick is held by another program."],
        "not_esp32s3" => L["This is not an ESP32-S3: nothing was written."],
        "mac_mismatch" => L["esptool talked to another stick than the chosen one: nothing was written."],
        "flash_too_small" => L["The flash of the stick is too small for this image: nothing was written."],
        "precheck_failed" => L["esptool could not read the stick: nothing was written. Unplug the stick, hold its button while plugging it in and try again."],
        "flash_failed" => L["Writing failed or the stick did not answer afterwards. Unplug it, hold its button while plugging it in and flash again."],
        "sha_mismatch" => L["The checksum of the image does not match: nothing was written."],
        "invalid_image" => L["This is not a valid firmware image for the ESP32-S3."],
        "no_bundled_image" => L["The package contains no firmware image."],
        "release_unavailable" => L["The newest release cannot be installed (no release, no checksum or offline)."],
        "needs_confirmation_overwrite" or "needs_confirmation_foreign_image" => L["Confirm that the current firmware may be overwritten."],
        _ => message,
    };

    /// <summary>
    /// The answer of "Check for updates".
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="check">The check result.</param>
    public static string ReleaseCheck(IStringLocalizer<Strings> L, StickReleaseCheck check) => check.Code switch
    {
        "ok" => L["Newest release: {0}", check.Image?.Tag ?? "?"],
        "no_checksum" => L["Release {0} has no checksum: it is not offered for installation.", check.Image?.Tag ?? "?"],
        "no_asset" => L["The newest release has no stick image."],
        "no_release" => L["There is no release yet."],
        "offline" => L["GitHub cannot be reached."],
        "rate_limited" => L["GitHub refused the request, try again later."],
        _ => L["The answer of GitHub could not be read."],
    };
}
