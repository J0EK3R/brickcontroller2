// Semantic check of a creation against the devices, sequences and macros of this installation.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// One finding of <see cref="CreationValidator"/>.
/// </summary>
/// <param name="Severity"><c>error</c> (the creation cannot work as it is) or <c>warning</c>.</param>
/// <param name="Code">Stable code: <c>unknown_device</c>, <c>channel_out_of_range</c>, <c>output_type_unsupported</c>, <c>unknown_sequence</c>, <c>unknown_macro</c>, <c>no_profiles</c>.</param>
/// <param name="Profile">Profile name, if the finding belongs to one.</param>
/// <param name="Event">Event description (<c>controller - type - code</c>), if any.</param>
/// <param name="DeviceId">Device id, if any.</param>
/// <param name="Channel">Channel, if any.</param>
/// <param name="Text">Explanation.</param>
public sealed record ValidationProblem(string Severity, string Code, string? Profile, string? Event, string? DeviceId, int? Channel, string Text)
{
    /// <summary>
    /// The finding as JSON.
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["severity"] = Severity, ["code"] = Code, ["text"] = Text };
        if (Profile is not null)
        {
            json["profile"] = Profile;
        }

        if (Event is not null)
        {
            json["event"] = Event;
        }

        if (DeviceId is not null)
        {
            json["device"] = DeviceId;
        }

        if (Channel is not null)
        {
            json["channel"] = Channel;
        }

        return json;
    }
}

/// <summary>
/// Checks missing devices, sequences, macros, channels beyond the device and unsupported output types. It never changes
/// anything. For an import these findings are only warnings (a backup made on another setup must stay importable).
/// </summary>
public sealed class CreationValidator
{
    private readonly IDeviceManager _devices;

    /// <summary>
    /// Creates the validator.
    /// </summary>
    /// <param name="devices">Source of the devices.</param>
    public CreationValidator(IDeviceManager devices)
    {
        _devices = devices;
    }

    /// <summary>
    /// Validates one creation.
    /// </summary>
    /// <param name="creation">The creation DTO (device ids already mapped).</param>
    /// <param name="sequenceNames">Names of the sequences that exist (the app finds a sequence by its exact name).</param>
    public IReadOnlyList<ValidationProblem> Validate(BundleCreation creation, IReadOnlySet<string> sequenceNames)
    {
        var devices = ToolJson.Snapshot(_devices.Devices).ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);
        var problems = new List<ValidationProblem>();
        if (creation.Profiles.Count == 0)
        {
            problems.Add(new ValidationProblem("warning", "no_profiles", null, null, null, null, "The creation has no controller profile, so it cannot be played."));
        }

        foreach (var profile in creation.Profiles)
        {
            foreach (var controllerEvent in profile.Events)
            {
                var label = $"{controllerEvent.ControllerId} - {controllerEvent.EventType} - {controllerEvent.EventCode}";
                foreach (var action in controllerEvent.Actions)
                {
                    CheckAction(action, profile.Name, label, devices, sequenceNames, problems);
                }
            }
        }

        return problems;
    }

    private static void CheckAction(BundleAction action, string profile, string label, Dictionary<string, Device> devices, IReadOnlySet<string> sequenceNames, List<ValidationProblem> problems)
    {
        ValidationProblem Problem(string code, string text) => new("error", code, profile, label, action.DeviceId, action.Channel == -1 ? null : action.Channel, text);

        var usesSequence = action.Button == nameof(ControllerButtonType.Sequence) || action.Axis == nameof(ControllerAxisType.Sequence);
        var usesMacro = action.Button == nameof(ControllerButtonType.Macro) || action.Axis == nameof(ControllerAxisType.Macro);
        if (usesSequence && !sequenceNames.Contains(action.Sequence))
        {
            problems.Add(Problem("unknown_sequence", $"The sequence '{action.Sequence}' does not exist."));
        }

        if (!devices.TryGetValue(action.DeviceId, out var device))
        {
            problems.Add(Problem("unknown_device", $"The device '{action.DeviceId}' is not stored (it shows as Missing in the app)."));
            return;
        }

        if (action.Channel >= device.NumberOfChannels)
        {
            problems.Add(Problem("channel_out_of_range", $"Channel {action.Channel} does not exist (the device has {device.NumberOfChannels} channels)."));
        }
        else if (action.Channel >= 0 && !usesMacro && !device.IsOutputTypeSupported(action.Channel, Enum.Parse<ChannelOutputType>(action.Output)))
        {
            problems.Add(Problem("output_type_unsupported", $"Channel {action.Channel} does not support the output type {action.Output}."));
        }

        if (usesMacro)
        {
            var model = ModelMapper.ToModel(action);
            if (!device.AvailableMacros.Any(model.IsValidMacro))
            {
                problems.Add(Problem("unknown_macro", $"The device offers no macro '{action.MacroId}' with this choice."));
            }
        }
    }
}
