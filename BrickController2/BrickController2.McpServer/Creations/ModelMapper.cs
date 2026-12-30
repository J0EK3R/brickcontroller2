// Conversion between the bundle DTOs and the app model. Always builds FRESH model objects.
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement.Macros;
using BrickController2.McpServer.Control;
using BrickController2.PlatformServices.InputDevice;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// Maps DTOs to model objects and back. A parsed or exported model never goes into an insert as it is: ids are
/// <c>[JsonIgnore]</c> in the app model (a deserialized object always has id 0) and the repository sets the foreign keys
/// itself, so a live object handed to an insert would be inserted twice or re-parented. Everything that is written is
/// therefore built here from the DTO.
/// </summary>
public static class ModelMapper
{
    /// <summary>
    /// Builds a new creation with all children from the DTO.
    /// </summary>
    /// <param name="dto">The creation DTO (already validated).</param>
    public static Creation ToModel(BundleCreation dto)
    {
        var creation = new Creation { Name = dto.Name };
        foreach (var profile in dto.Profiles)
        {
            var model = new ControllerProfile { Name = profile.Name };
            foreach (var controllerEvent in profile.Events)
            {
                var eventModel = new ControllerEvent
                {
                    ControllerId = controllerEvent.ControllerId,
                    EventType = EnumNames.Parse<InputDeviceEventType>(controllerEvent.EventType),
                    EventCode = controllerEvent.EventCode,
                };
                foreach (var action in controllerEvent.Actions)
                {
                    eventModel.ControllerActions.Add(ToModel(action));
                }

                model.ControllerEvents.Add(eventModel);
            }

            creation.ControllerProfiles.Add(model);
        }

        return creation;
    }

    /// <summary>
    /// Builds a new action from the DTO.
    /// </summary>
    /// <param name="dto">The action DTO.</param>
    public static ControllerAction ToModel(BundleAction dto) => new()
    {
        DeviceId = dto.DeviceId,
        Channel = dto.Channel,
        ChannelOutputType = EnumNames.Parse<ChannelOutputType>(dto.Output),
        IsInvert = dto.Invert,
        ButtonType = EnumNames.Parse<ControllerButtonType>(dto.Button),
        AxisType = EnumNames.Parse<ControllerAxisType>(dto.Axis),
        AxisCharacteristic = EnumNames.Parse<ControllerAxisCharacteristic>(dto.Characteristic),
        MaxOutputPercent = dto.MaxOutputPercent,
        AxisActiveZonePercent = dto.ActiveZonePercent,
        AxisDeadZonePercent = dto.DeadZonePercent,
        MaxServoAngle = dto.MaxServoAngle,
        ServoBaseAngle = dto.ServoBaseAngle,
        StepperAngle = dto.StepperAngle,
        SequenceName = dto.Sequence,
        MacroId = dto.MacroId,
        MacroChoice = new MacroChoiceValue(NormalizeChoice(dto.MacroChoice)),
    };

    /// <summary>
    /// Builds a new sequence from the DTO.
    /// </summary>
    /// <param name="dto">The sequence DTO.</param>
    public static Sequence ToModel(BundleSequence dto) => new()
    {
        Name = dto.Name,
        Loop = dto.Loop,
        Interpolate = dto.Interpolate,
        ControlPoints = ToPoints(dto),
    };

    /// <summary>
    /// Builds new control point objects from the DTO (also used to replace the points of a stored sequence).
    /// </summary>
    /// <param name="dto">The sequence DTO.</param>
    public static ObservableCollection<SequenceControlPoint> ToPoints(BundleSequence dto)
        => new(dto.Points.Select(p => new SequenceControlPoint { Value = (float)p.Value, DurationMs = p.DurationMs }));

    /// <summary>
    /// Describes a stored (or parsed) creation as DTO. Enum values that the app does not define are refused.
    /// </summary>
    /// <param name="creation">The creation.</param>
    public static BundleCreation FromModel(Creation creation)
    {
        var dto = new BundleCreation { Name = creation.Name };
        foreach (var profile in creation.ControllerProfiles)
        {
            var profileDto = new BundleProfile { Name = profile.Name };
            foreach (var controllerEvent in profile.ControllerEvents)
            {
                var eventDto = new BundleEvent
                {
                    ControllerId = controllerEvent.ControllerId,
                    EventType = EnumNames.Name(controllerEvent.EventType),
                    EventCode = controllerEvent.EventCode,
                };
                eventDto.Actions.AddRange(controllerEvent.ControllerActions.Select(FromModel));
                profileDto.Events.Add(eventDto);
            }

            dto.Profiles.Add(profileDto);
        }

        return dto;
    }

    /// <summary>
    /// Describes an action as DTO.
    /// </summary>
    /// <param name="action">The action.</param>
    public static BundleAction FromModel(ControllerAction action) => new()
    {
        DeviceId = action.DeviceId ?? string.Empty,
        Channel = action.Channel,
        Output = EnumNames.Name(action.ChannelOutputType),
        Invert = action.IsInvert,
        Button = EnumNames.Name(action.ButtonType),
        Axis = EnumNames.Name(action.AxisType),
        Characteristic = EnumNames.Name(action.AxisCharacteristic),
        MaxOutputPercent = action.MaxOutputPercent,
        ActiveZonePercent = action.AxisActiveZonePercent,
        DeadZonePercent = action.AxisDeadZonePercent,
        MaxServoAngle = action.MaxServoAngle,
        ServoBaseAngle = action.ServoBaseAngle,
        StepperAngle = action.StepperAngle,
        Sequence = action.SequenceName ?? string.Empty,
        MacroId = action.MacroId ?? string.Empty,
        MacroChoice = NormalizeChoice(action.MacroChoice.Value),
    };

    /// <summary>
    /// Describes a stored (or parsed) sequence as DTO.
    /// </summary>
    /// <param name="sequence">The sequence.</param>
    public static BundleSequence FromModel(Sequence sequence)
    {
        var dto = new BundleSequence { Name = sequence.Name, Loop = sequence.Loop, Interpolate = sequence.Interpolate };
        dto.Points.AddRange((sequence.ControlPoints ?? []).Select(p => new BundlePoint(Math.Round((double)p.Value, 6), p.DurationMs)));
        return dto;
    }

    /// <summary>
    /// Removes the type drift of a macro choice that a JSON round trip causes (long to int, double to float).
    /// Supported are null, string, bool and numbers; anything else is refused.
    /// </summary>
    /// <param name="value">The boxed value.</param>
    public static object? NormalizeChoice(object? value) => value switch
    {
        null => null,
        string or bool or int => value,
        long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
        short or sbyte or byte or ushort => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        float f => f,
        double d => (float)d,
        _ => throw ControlErrors.Make(ControlErrors.InvalidBundle, $"macroChoice of type {value.GetType().Name} is not supported (use a string, boolean or number)."),
    };
}

/// <summary>
/// Enum names for the bundle: written and read by NAME, so the file survives a reordering of the enum members.
/// </summary>
public static class EnumNames
{
    /// <summary>
    /// The name of a defined enum value; undefined numbers are refused.
    /// </summary>
    /// <param name="value">The value.</param>
    public static string Name<T>(T value) where T : struct, Enum
        => Enum.IsDefined(value) ? value.ToString() : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{typeof(T).Name} value {Convert.ToInt64(value, CultureInfo.InvariantCulture)} is not defined.");

    /// <summary>
    /// Parses a member name (case-insensitive, no numbers).
    /// </summary>
    /// <param name="name">The name.</param>
    public static T Parse<T>(string name) where T : struct, Enum
        => TryParse<T>(name, out var value) ? value : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"'{name}' is not a {typeof(T).Name}.");

    /// <summary>
    /// Tries to parse a member name (case-insensitive, numbers are refused).
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="value">The parsed value.</param>
    public static bool TryParse<T>(string name, out T value) where T : struct, Enum
    {
        value = default;
        return !string.IsNullOrEmpty(name) && !char.IsDigit(name[0]) && name[0] != '-' && Enum.TryParse(name, true, out value) && Enum.IsDefined(value);
    }

    /// <summary>
    /// The member names of an enum (for error texts).
    /// </summary>
    public static string List<T>() where T : struct, Enum => string.Join("|", Enum.GetNames<T>());
}
