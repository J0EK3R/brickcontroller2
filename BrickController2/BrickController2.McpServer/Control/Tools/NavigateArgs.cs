// Argument parsing, id resolution and the channel test action of the navigate tool (no UI access).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// What <c>navigate</c> shall do.
/// </summary>
public enum NavigateAction
{
    /// <summary>
    /// Close every page down to the start page.
    /// </summary>
    Home,

    /// <summary>
    /// Close the top page.
    /// </summary>
    Back,

    /// <summary>
    /// Open a whitelisted page.
    /// </summary>
    Open,
}

/// <summary>
/// The validated arguments of one <c>navigate</c> call.
/// </summary>
/// <param name="Action">The action.</param>
/// <param name="Page">The page to open (only with <see cref="NavigateAction.Open"/>).</param>
/// <param name="DeviceId">Device id as given.</param>
/// <param name="Channel">Channel of the channel setup page.</param>
/// <param name="Creation">Creation id or name as given.</param>
/// <param name="Profile">Controller profile id or name as given.</param>
/// <param name="TimeoutMs">Longest wait for the devices to settle (after closing pages, or after opening a page that connects).</param>
/// <param name="WatchMs">Length of the watch for orphaned device connections after home / back (0 = no watch).</param>
public sealed record NavigateRequest(NavigateAction Action, OpenPageKind? Page, string? DeviceId, int? Channel, string? Creation, string? Profile, int TimeoutMs, int WatchMs);

/// <summary>
/// Pure helpers of the navigate tool: nothing here touches the UI, so a bad request is refused before any dispatch.
/// </summary>
public static class NavigateArgs
{
    /// <summary>
    /// All property names of the tool.
    /// </summary>
    public static readonly string[] Properties = ["action", "page", "deviceId", "channel", "creation", "profile", "timeoutMs", "watchMs"];

    /// <summary>
    /// The JSON names of the pages, in the order of <see cref="OpenPageKind"/>.
    /// </summary>
    public static readonly string[] PageNames = ["settings", "devices", "device", "device_settings", "channel_setup", "creation", "player"];

    /// <summary>
    /// Default wait for the devices to settle after closing pages.
    /// </summary>
    public const int DefaultTimeoutMs = 15000;

    /// <summary>
    /// Default length of the watch for orphaned device connections after home / back. The connect loop of a dead page
    /// view model reconnects about 1.5 s after a disconnect, and a hub connect takes up to about 4 s.
    /// </summary>
    public const int DefaultWatchMs = 3000;

    /// <summary>
    /// Parses and validates the arguments (shape only; ids are resolved later).
    /// </summary>
    /// <param name="arguments">The call arguments.</param>
    public static NavigateRequest Parse(ToolArguments arguments)
    {
        var args = ControlArgs.From(arguments, Properties);
        var action = args.GetRequiredString("action") switch
        {
            "home" => NavigateAction.Home,
            "back" => NavigateAction.Back,
            "open" => NavigateAction.Open,
            _ => throw new McpArgumentException("Argument 'action' must be 'home', 'back' or 'open'."),
        };

        var request = new NavigateRequest(
            action,
            action == NavigateAction.Open ? ParsePage(args) : null,
            args.GetString("deviceId"),
            args.Has("channel") ? args.GetInt("channel", 0, 0, 255) : null,
            args.GetIdOrName("creation"),
            args.GetIdOrName("profile"),
            args.GetInt("timeoutMs", DefaultTimeoutMs, 1000, 30000),
            args.GetInt("watchMs", DefaultWatchMs, 0, 10000));
        CheckArgumentCombination(request, args);
        return request;
    }

    /// <summary>
    /// Resolves a creation by id (when the text is a number of an existing creation) or by name (case-insensitive).
    /// </summary>
    /// <param name="creations">Snapshot of the creations.</param>
    /// <param name="key">Id or name.</param>
    public static Creation ResolveCreation(IReadOnlyList<Creation> creations, string key)
    {
        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && creations.FirstOrDefault(c => c.Id == id) is { } byId)
        {
            return byId;
        }

        var byName = creations.Where(c => string.Equals(c.Name, key, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count switch
        {
            1 => byName[0],
            0 => throw ControlErrors.Make(ControlErrors.UnknownCreation, $"No creation with id or name '{key}'."),
            _ => throw ControlErrors.Make(ControlErrors.Ambiguous, $"The name '{key}' matches several creations; use one of the ids: {string.Join(", ", byName.Select(c => c.Id))}."),
        };
    }

    /// <summary>
    /// Resolves a sequence by id (when the text is a number of an existing sequence) or by name (case-insensitive).
    /// </summary>
    /// <param name="sequences">Snapshot of the sequences.</param>
    /// <param name="key">Id or name.</param>
    public static Sequence ResolveSequence(IReadOnlyList<Sequence> sequences, string key)
    {
        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && sequences.FirstOrDefault(s => s.Id == id) is { } byId)
        {
            return byId;
        }

        var byName = sequences.Where(s => string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count switch
        {
            1 => byName[0],
            0 => throw ControlErrors.Make(ControlErrors.UnknownSequence, $"No sequence with id or name '{key}'."),
            _ => throw ControlErrors.Make(ControlErrors.Ambiguous, $"The name '{key}' matches several sequences; use one of the ids: {string.Join(", ", byName.Select(s => s.Id))}."),
        };
    }

    /// <summary>
    /// Resolves a controller profile of a creation by id or name; without a key the answer is null (the page takes its first profile).
    /// </summary>
    /// <param name="creation">The creation.</param>
    /// <param name="key">Id or name, or null.</param>
    public static ControllerProfile? ResolveProfile(Creation creation, string? key)
    {
        var profiles = creation.ControllerProfiles.ToList();
        if (profiles.Count == 0)
        {
            throw ControlErrors.Make(ControlErrors.UnknownProfile, $"Creation '{creation.Name}' has no controller profile, so it cannot be played.");
        }

        if (key is null)
        {
            return null;
        }

        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && profiles.FirstOrDefault(p => p.Id == id) is { } byId)
        {
            return byId;
        }

        var byName = profiles.Where(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count switch
        {
            1 => byName[0],
            0 => throw ControlErrors.Make(ControlErrors.UnknownProfile, $"Creation '{creation.Name}' has no profile with id or name '{key}'."),
            _ => throw ControlErrors.Make(ControlErrors.Ambiguous, $"The name '{key}' matches several profiles; use one of the ids: {string.Join(", ", byName.Select(p => p.Id))}."),
        };
    }

    /// <summary>
    /// The unsaved action the channel setup page needs. It copies what the device page builds for its channel test.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="channel">Channel number (already range checked).</param>
    public static ControllerAction CreateChannelTestAction(Device device, int channel) => new()
    {
        DeviceId = device.Id,
        Channel = channel,
        MaxServoAngle = ControllerDefaults.DEFAULT_MAX_SERVO_ANGLE,
        ServoBaseAngle = ControllerDefaults.DEFAULT_SERVO_BASE_ANGLE,
        StepperAngle = ControllerDefaults.DEFAULT_STEPPER_ANGLE,

        // First supported output type, as the device page chooses it.
        ChannelOutputType = device.IsOutputTypeSupported(channel, ChannelOutputType.ServoMotor)
            ? ChannelOutputType.ServoMotor
            : ChannelOutputType.StepperMotor,
    };

    // The page name must be given and on the whitelist; an unknown name is a tool error that lists the allowed ones.
    private static OpenPageKind ParsePage(ControlArgs args)
    {
        var name = args.GetRequiredString("page");
        var index = Array.IndexOf(PageNames, name);
        return index >= 0
            ? (OpenPageKind)index
            : throw ControlErrors.Make(ControlErrors.UnknownPage, $"Unknown page '{name}'. Allowed: {string.Join(", ", PageNames)}.");
    }

    // Exactly the arguments the action / page needs: no missing, no extra ones.
    private static void CheckArgumentCombination(NavigateRequest request, ControlArgs args)
    {
        var required = request.Page switch
        {
            OpenPageKind.Device or OpenPageKind.DeviceSettings => new[] { "deviceId" },
            OpenPageKind.ChannelSetup => ["deviceId", "channel"],
            OpenPageKind.Creation => ["creation"],
            OpenPageKind.Player => ["creation"],
            _ => [],
        };
        var optional = request.Page == OpenPageKind.Player ? new[] { "profile" } : [];
        var allowed = required.Concat(optional).Concat(request.Action == NavigateAction.Open ? ["action", "page", "timeoutMs"] : ["action", "timeoutMs", "watchMs"]).ToHashSet(StringComparer.Ordinal);

        foreach (var name in Properties.Where(args.Has).Where(n => !allowed.Contains(n)))
        {
            throw new McpArgumentException(request.Action == NavigateAction.Open
                ? $"Argument '{name}' is not used by page '{PageNames[(int)request.Page!.Value]}'."
                : $"Argument '{name}' is only allowed with action 'open'.");
        }

        foreach (var name in required.Where(n => !args.Has(n)))
        {
            throw new McpArgumentException($"Argument '{name}' is required for page '{PageNames[(int)request.Page!.Value]}'.");
        }
    }
}
