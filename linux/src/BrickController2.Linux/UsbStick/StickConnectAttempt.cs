// StickConnectAttempt: tells one connect attempt why it got no advertiser when the USB stick had no free set.
using System;
using System.Collections.Generic;
using System.Threading;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Why a connect attempt got no advertiser because of a full USB stick.
/// </summary>
public enum StickRefusal
{
    /// <summary>
    /// Not the stick (or no refusal at all): another reason, or the connect worked.
    /// </summary>
    None,

    /// <summary>
    /// Mode Only: every set of the stick is leased and the kernel advertiser must not be used.
    /// </summary>
    NoFreeSetOnly,

    /// <summary>
    /// Mode Auto: every set of the stick is leased and the kernel advertiser failed as well.
    /// </summary>
    NoFreeSetNoFallback,
}

/// <summary>
/// Watches ONE connect attempt (one async flow) for a refusal of the USB stick. A caller that wants to explain a failed
/// connect calls <see cref="Begin"/> before it asks the device to connect and reads <see cref="Refusal"/> afterwards. The
/// advertiser factory reports into the attempt of the current flow (an <see cref="AsyncLocal{T}"/>, the same technique as the
/// MCP connect marker), so the reason belongs to exactly this attempt: another device that was refused earlier, or in a
/// concurrent flow, never leaks into it.
/// </summary>
public sealed class StickConnectAttempt : IDisposable
{
    /// <summary>
    /// Reason text of <see cref="StickRefusal.NoFreeSetOnly"/>. It is the one source of the wording: the MCP error uses it as it
    /// is and the web pages use it as the key of the localised text (see the web resource files).
    /// </summary>
    public const string NoFreeSetOnlyText = "No free advertising slot on the USB stick (Only mode). Release a device or set the stick mode to Auto.";

    /// <summary>
    /// Reason text of <see cref="StickRefusal.NoFreeSetNoFallback"/> (same rules as <see cref="NoFreeSetOnlyText"/>).
    /// </summary>
    public const string NoFreeSetNoFallbackText = "No free advertising slot on the USB stick and no kernel advertiser either. Release a device.";

    /// <summary>
    /// Every reason text. The web resources have to hold each of them (as key, with the German translation as value); a test
    /// checks that.
    /// </summary>
    public static IReadOnlyList<string> AllTexts { get; } = [NoFreeSetOnlyText, NoFreeSetNoFallbackText];

    private static readonly AsyncLocal<StickConnectAttempt?> Current = new();

    private readonly StickConnectAttempt? _previous;
    private LinuxUsbAdvertiserMode? _fullInMode;
    private volatile bool _noAdvertiser;

    private StickConnectAttempt(StickConnectAttempt? previous) => _previous = previous;

    /// <summary>
    /// Starts watching the current async flow until the returned attempt is disposed (attempts nest).
    /// </summary>
    public static StickConnectAttempt Begin()
    {
        var attempt = new StickConnectAttempt(Current.Value);
        Current.Value = attempt;
        return attempt;
    }

    /// <summary>
    /// The stick refused a device because every set is leased (called by the advertiser selector).
    /// </summary>
    /// <param name="mode">The stick mode at that moment.</param>
    internal static void NoteStickFull(LinuxUsbAdvertiserMode mode)
    {
        if (Current.Value is { } attempt)
        {
            attempt._fullInMode = mode;
        }
    }

    /// <summary>
    /// The advertiser factory ends without any advertiser for the device (called by the Bluetooth service).
    /// </summary>
    internal static void NoteNoAdvertiser()
    {
        if (Current.Value is { } attempt)
        {
            attempt._noAdvertiser = true;
        }
    }

    /// <summary>
    /// The stick is the reason when it was full AND the device ended without advertiser: with Auto a full stick alone is no
    /// reason (the device runs on the kernel advertiser).
    /// </summary>
    public StickRefusal Refusal => !_noAdvertiser || _fullInMode is not { } mode
        ? StickRefusal.None
        : mode == LinuxUsbAdvertiserMode.Only ? StickRefusal.NoFreeSetOnly : StickRefusal.NoFreeSetNoFallback;

    /// <summary>
    /// The English reason for <see cref="Refusal"/> (null for <see cref="StickRefusal.None"/>), ready for an error message.
    /// </summary>
    public string? Reason => Refusal switch
    {
        StickRefusal.NoFreeSetOnly => NoFreeSetOnlyText,
        StickRefusal.NoFreeSetNoFallback => NoFreeSetNoFallbackText,
        _ => null,
    };

    /// <summary>
    /// Ends the watch of this flow and restores the attempt that was current before.
    /// </summary>
    public void Dispose() => Current.Value = _previous;
}
