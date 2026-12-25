// ActionEditorModel: the editing rules of one controller action (every field of ControllerAction), independent of markup.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.DeviceManagement.Macros;
using BrickController2.PlatformServices.InputDevice;

namespace BrickController2.Web.Services;

/// <summary>
/// Holds a draft copy of a <see cref="ControllerAction"/> plus the device it targets and decides which fields apply,
/// which choices are offered and whether the draft can be saved. The rules mirror the action page of the app
/// (scope, channel, output type, servo / stepper angles, button / axis type, characteristic, zones, sequence, macro).
/// </summary>
public sealed class ActionEditorModel
{
    private readonly IDeviceManager _devices;
    private readonly ICreationManager _creations;

    /// <summary>
    /// Creates the model for an input of the given type.
    /// </summary>
    /// <param name="devices">Device manager (device lookup).</param>
    /// <param name="creations">Creation manager (sequences, saving).</param>
    /// <param name="eventType">Type of the input the action belongs to (button or axis).</param>
    /// <param name="existing">Action to edit, or null for a new one.</param>
    /// <param name="preferredDeviceId">Device preselected for a new action.</param>
    public ActionEditorModel(IDeviceManager devices, ICreationManager creations, InputDeviceEventType eventType, ControllerAction? existing, string? preferredDeviceId = null)
    {
        _devices = devices;
        _creations = creations;
        EventType = eventType;
        Existing = existing;
        if (existing is not null)
        {
            CopyFrom(existing);
            Device = devices.GetDeviceById(existing.DeviceId);
        }
        else
        {
            Draft.MaxServoAngle = ControllerDefaults.DEFAULT_MAX_SERVO_ANGLE;
            Draft.ServoBaseAngle = ControllerDefaults.DEFAULT_SERVO_BASE_ANGLE;
            Draft.StepperAngle = ControllerDefaults.DEFAULT_STEPPER_ANGLE;
            Draft.MaxOutputPercent = 100;
            Draft.AxisActiveZonePercent = 100;
            Device = devices.GetDeviceById(preferredDeviceId) ?? Snapshots.Take(devices.Devices).FirstOrDefault(d => d.HasOutputChannel);
            if (Device is not null)
            {
                Draft.DeviceId = Device.Id;
                EnsureChannelSettings();
            }
        }
    }

    /// <summary>
    /// The action being edited, or null for a new one.
    /// </summary>
    public ControllerAction? Existing { get; }

    /// <summary>
    /// The editable copy.
    /// </summary>
    public ControllerAction Draft { get; } = new();

    /// <summary>
    /// Type of the input (button or axis) that decides which fields exist.
    /// </summary>
    public InputDeviceEventType EventType { get; }

    /// <summary>
    /// The targeted device, or null when none is chosen / it was deleted.
    /// </summary>
    public Device? Device { get; private set; }

    /// <summary>
    /// True when the action addresses a channel (false: device level macro).
    /// </summary>
    public bool IsChannelScope => Draft.Channel != ControllerAction.NoChannel;

    /// <summary>
    /// True for an axis input.
    /// </summary>
    public bool IsAxis => EventType == InputDeviceEventType.Axis;

    /// <summary>
    /// Devices that can be chosen (the ones with output channels).
    /// </summary>
    public IReadOnlyList<Device> Devices => Snapshots.Take(_devices.Devices).Where(d => d.HasOutputChannel).ToList();

    /// <summary>
    /// Macros of the device that fit the current scope and channel.
    /// </summary>
    public IReadOnlyList<MacroDescriptor> Macros => Device is null ? [] : Device.AvailableMacros
        .Where(m => m.Scope == CurrentMacroScope && (!IsChannelScope || m.SupportsChannel(Draft.Channel))).ToList();

    /// <summary>
    /// The chosen macro, or null.
    /// </summary>
    public MacroDescriptor? SelectedMacro => Device?.AvailableMacros.FirstOrDefault(m => m.Id == Draft.MacroId && m.Scope == CurrentMacroScope);

    /// <summary>
    /// Names of all sequences.
    /// </summary>
    public IReadOnlyList<string> SequenceNames => Snapshots.Take(_creations.Sequences).Select(s => s.Name).ToList();

    /// <summary>
    /// The device level scope is only offered for button inputs on devices with device macros.
    /// </summary>
    public bool SupportsDeviceScope => EventType == InputDeviceEventType.Button && DeviceSupportsMacroScope(MacroScope.Device);

    /// <summary>
    /// The invert switch is hidden for macros.
    /// </summary>
    public bool ShowInvert => Draft.ButtonType != ControllerButtonType.Macro;

    /// <summary>
    /// The output type choice exists when the channel can drive a servo or a stepper.
    /// </summary>
    public bool ShowOutputType => Device is not null && IsChannelScope
        && (Device.IsOutputTypeSupported(Draft.Channel, ChannelOutputType.ServoMotor) || Device.IsOutputTypeSupported(Draft.Channel, ChannelOutputType.StepperMotor));

    /// <summary>
    /// Servo angles need a servo output on a channel whose maximum angle can be changed.
    /// </summary>
    public bool ShowServo => Device is not null && IsChannelScope && Draft.ChannelOutputType == ChannelOutputType.ServoMotor && Device.CanChangeMaxServoAngle(Draft.Channel);

    /// <summary>
    /// The stepper angle needs a stepper output.
    /// </summary>
    public bool ShowStepper => IsChannelScope && Draft.ChannelOutputType == ChannelOutputType.StepperMotor;

    /// <summary>
    /// The maximum output only applies to normal motors (and not to macros).
    /// </summary>
    public bool ShowMaxOutput => Draft.ChannelOutputType == ChannelOutputType.NormalMotor && Draft.ButtonType != ControllerButtonType.Macro;

    /// <summary>
    /// Button behaviour exists for button inputs.
    /// </summary>
    public bool ShowButtonType => !IsAxis;

    /// <summary>
    /// Axis behaviour exists for axis inputs.
    /// </summary>
    public bool ShowAxisType => IsAxis;

    /// <summary>
    /// Characteristic exists for axes that drive an output directly.
    /// </summary>
    public bool ShowCharacteristic => IsAxis && Draft.AxisType is not (ControllerAxisType.Sequence or ControllerAxisType.Macro);

    /// <summary>
    /// Active and dead zones exist for axes.
    /// </summary>
    public bool ShowZones => IsAxis;

    /// <summary>
    /// The sequence picker is shown for sequence behaviours.
    /// </summary>
    public bool ShowSequence => Draft.ButtonType == ControllerButtonType.Sequence || Draft.AxisType == ControllerAxisType.Sequence;

    /// <summary>
    /// The macro picker is shown for macro behaviours on devices with macros.
    /// </summary>
    public bool ShowMacro => (Draft.ButtonType == ControllerButtonType.Macro || Draft.AxisType == ControllerAxisType.Macro) && Device?.SupportsMacros == true;

    /// <summary>
    /// The choice picker is shown when the chosen macro has choices.
    /// </summary>
    public bool ShowMacroChoice => SelectedMacro?.Choices.Count > 0;

    /// <summary>
    /// Button behaviours that fit the scope (macro only where the device offers it).
    /// </summary>
    public IReadOnlyList<ControllerButtonType> ButtonTypes
    {
        get
        {
            var allowMacro = SupportsMacroScope(CurrentMacroScope);
            return Enum.GetValues<ControllerButtonType>()
                .Where(t => (IsChannelScope && t != ControllerButtonType.Macro) || (allowMacro && t == ControllerButtonType.Macro)).ToList();
        }
    }

    /// <summary>
    /// Axis behaviours (macro only on channel scope of a device with channel macros).
    /// </summary>
    public IReadOnlyList<ControllerAxisType> AxisTypes
    {
        get
        {
            var allowMacro = IsChannelScope && DeviceSupportsMacroScope(MacroScope.Channel);
            return Enum.GetValues<ControllerAxisType>().Where(t => allowMacro || t != ControllerAxisType.Macro).ToList();
        }
    }

    /// <summary>
    /// Output types the current channel supports.
    /// </summary>
    public IReadOnlyList<ChannelOutputType> OutputTypes => Device is null || !IsChannelScope
        ? [ChannelOutputType.NormalMotor]
        : Enum.GetValues<ChannelOutputType>().Where(t => Device.IsOutputTypeSupported(Draft.Channel, t)).ToList();

    private MacroScope CurrentMacroScope => IsChannelScope ? MacroScope.Channel : MacroScope.Device;

    /// <summary>
    /// Chooses the device; macro choices are reset and channel settings re-validated.
    /// </summary>
    /// <param name="device">The new device.</param>
    public void SetDevice(Device device)
    {
        if (Device is not null && Device.Id != device.Id)
        {
            Draft.MacroId = string.Empty;
            Draft.MacroChoice = default;
        }

        Device = device;
        Draft.DeviceId = device.Id;
        if (!IsChannelScope && !SupportsDeviceScope)
        {
            Draft.MacroId = string.Empty;
            Draft.MacroChoice = default;
            Draft.Channel = 0;
        }

        if (Draft.ButtonType == ControllerButtonType.Macro && !SupportsMacroScope(CurrentMacroScope))
        {
            Draft.ButtonType = ControllerButtonType.Normal;
        }

        EnsureChannelSettings();
    }

    /// <summary>
    /// Switches between channel scope and device level (macro) scope.
    /// </summary>
    /// <param name="channelScope">True for a channel.</param>
    public void SetScope(bool channelScope)
    {
        if (channelScope == IsChannelScope || (!channelScope && !SupportsDeviceScope))
        {
            return;
        }

        Draft.MacroId = string.Empty;
        Draft.MacroChoice = default;
        if (channelScope)
        {
            Draft.Channel = 0;
            if (Draft.ButtonType == ControllerButtonType.Macro)
            {
                Draft.ButtonType = ControllerButtonType.Normal;
            }

            EnsureChannelSettings();
        }
        else
        {
            Draft.ButtonType = ControllerButtonType.Macro;
            Draft.Channel = ControllerAction.NoChannel;
        }
    }

    /// <summary>
    /// Chooses a channel and keeps the output type and macro valid for it.
    /// </summary>
    /// <param name="channel">The channel number.</param>
    public void SetChannel(int channel)
    {
        Draft.Channel = channel;
        EnsureChannelSettings();
        var macro = Device?.AvailableMacros.FirstOrDefault(m => m.Id == Draft.MacroId && m.Scope == MacroScope.Channel);
        if (macro is not null && !macro.SupportsChannel(channel))
        {
            Draft.MacroId = string.Empty;
            Draft.MacroChoice = default;
        }
    }

    /// <summary>
    /// Chooses a button behaviour.
    /// </summary>
    /// <param name="type">The behaviour.</param>
    public void SetButtonType(ControllerButtonType type)
    {
        Draft.ButtonType = type;
        EnsureChannelSettings();
    }

    /// <summary>
    /// Chooses a macro (and its first choice).
    /// </summary>
    /// <param name="macro">The macro.</param>
    public void SetMacro(MacroDescriptor macro)
    {
        if (Draft.MacroId != macro.Id)
        {
            Draft.MacroChoice = macro.Choices.Count > 0 ? macro.Choices[0].Value : default;
        }

        Draft.MacroId = macro.Id;
    }

    /// <summary>
    /// Chooses a macro choice by index of <see cref="MacroDescriptor.Choices"/>.
    /// </summary>
    /// <param name="index">Index of the choice.</param>
    public void SetMacroChoice(int index)
    {
        if (SelectedMacro is { } macro && index >= 0 && index < macro.Choices.Count)
        {
            Draft.MacroChoice = macro.Choices[index].Value;
        }
    }

    /// <summary>
    /// Index of the chosen macro choice, or -1.
    /// </summary>
    public int SelectedChoiceIndex
    {
        get
        {
            var macro = SelectedMacro;
            if (macro is null || !Draft.MacroChoice.HasValue)
            {
                return -1;
            }

            for (var i = 0; i < macro.Choices.Count; i++)
            {
                if (macro.Choices[i].Value.ValueEquals(Draft.MacroChoice))
                {
                    return i;
                }
            }

            return -1;
        }
    }

    /// <summary>
    /// Checks the draft; returns a message for the first problem or null when it can be saved.
    /// </summary>
    public string? Validate()
    {
        if (Device is null)
        {
            return UiText.Key("Choose a device first.");
        }

        if (Draft.MaxOutputPercent is < 0 or > 100)
        {
            return UiText.Key("Maximum output must be between 0 and 100 %.");
        }

        if (Draft.AxisActiveZonePercent is < 10 or > 100 || Draft.AxisDeadZonePercent is < 0 or > 100)
        {
            return UiText.Key("Active zone must be 10-100 % and dead zone 0-100 %.");
        }

        if (Draft.AxisDeadZonePercent >= Draft.AxisActiveZonePercent && IsAxis)
        {
            return UiText.Key("The dead zone must be smaller than the active zone.");
        }

        if (IsChannelScope && (Draft.Channel < 0 || Draft.Channel >= Device.NumberOfChannels))
        {
            return UiText.Key("The channel does not exist on this device.");
        }

        if (ShowSequence && !SequenceNames.Contains(Draft.SequenceName))
        {
            return UiText.Key("Choose an existing sequence.");
        }

        if (ShowMacro && (SelectedMacro is null || (SelectedMacro.Choices.Count > 0 && SelectedChoiceIndex < 0)))
        {
            return SelectedMacro?.Choices.Count > 0 ? UiText.Key("Choose a macro and its option.") : UiText.Key("Choose a macro.");
        }

        return null;
    }

    /// <summary>
    /// Stores the draft: updates the existing action or adds one to the input.
    /// </summary>
    /// <param name="controllerEvent">Input a new action is added to (ignored when editing).</param>
    public async Task SaveAsync(ControllerEvent controllerEvent)
    {
        var d = Draft;
        // fields that do not apply to the chosen behaviour are stored with neutral values like the app does
        var sequence = ShowSequence ? d.SequenceName : string.Empty;
        var macroId = ShowMacro ? d.MacroId : string.Empty;
        var macroChoice = ShowMacro ? d.MacroChoice : default;
        if (Existing is not null)
        {
            await _creations.UpdateControllerActionAsync(Existing, d.DeviceId, d.Channel, d.IsInvert, d.ButtonType, d.AxisType, d.AxisCharacteristic,
                d.MaxOutputPercent, d.AxisActiveZonePercent, d.AxisDeadZonePercent, d.ChannelOutputType, d.MaxServoAngle, d.ServoBaseAngle, d.StepperAngle,
                sequence, macroId, macroChoice);
        }
        else
        {
            await _creations.AddOrUpdateControllerActionAsync(controllerEvent, d.DeviceId, d.Channel, d.IsInvert, d.ButtonType, d.AxisType, d.AxisCharacteristic,
                d.MaxOutputPercent, d.AxisActiveZonePercent, d.AxisDeadZonePercent, d.ChannelOutputType, d.MaxServoAngle, d.ServoBaseAngle, d.StepperAngle,
                sequence, macroId, macroChoice);
        }
    }

    /// <summary>
    /// Samples the response curve of the axis settings (dead zone, active zone, characteristic, invert, maximum output),
    /// the same maths the play logic applies. Used for the preview chart.
    /// </summary>
    /// <param name="points">Number of samples from -1 to +1.</param>
    /// <returns>Pairs of (input, output percent -100..100).</returns>
    public IReadOnlyList<(double Input, double Output)> Curve(int points = 41)
    {
        var result = new List<(double, double)>(points);
        for (var i = 0; i < points; i++)
        {
            var input = -1.0 + 2.0 * i / (points - 1);
            result.Add((input, ApplyCurve(Draft, input) * (ShowMaxOutput ? Draft.MaxOutputPercent : 100) / 100.0));
        }

        return result;
    }

    /// <summary>
    /// One axis value through invert, dead zone, active zone and characteristic; the result is clamped to -100..100 %.
    /// </summary>
    /// <param name="action">Axis settings.</param>
    /// <param name="value">Input value -1..1.</param>
    public static double ApplyCurve(ControllerAction action, double value)
    {
        value = action.IsInvert ? -value : value;
        var dead = action.AxisDeadZonePercent / 100.0;
        if (dead > 0)
        {
            if (Math.Abs(value) <= dead)
            {
                return 0;
            }

            value = value < 0 ? (value + dead) / (1 - dead) : (value - dead) / (1 - dead);
        }

        value = action.AxisActiveZonePercent > 0 ? value * 100.0 / action.AxisActiveZonePercent : value;
        value = Math.Clamp(value, -1, 1);
        value = action.AxisCharacteristic switch
        {
            ControllerAxisCharacteristic.Exponential => value * value * value,
            ControllerAxisCharacteristic.Logarithmic => Math.Sign(value) * Math.Pow(Math.Abs(value), 1.0 / 3),
            _ => value,
        };
        return value * 100;
    }

    private bool SupportsMacroScope(MacroScope scope) => EventType == InputDeviceEventType.Button && DeviceSupportsMacroScope(scope);

    private bool DeviceSupportsMacroScope(MacroScope scope) =>
        Device?.SupportsMacros == true && (Device.SupportsDynamicMacros || Device.AvailableMacros.Any(m => m.Scope == scope));

    /// <summary>
    /// Keeps the channel inside the device and the output type inside what the channel supports.
    /// </summary>
    private void EnsureChannelSettings()
    {
        if (Device is null || (!IsChannelScope && Draft.ButtonType == ControllerButtonType.Macro))
        {
            return;
        }

        if (!IsChannelScope || Draft.Channel >= Device.NumberOfChannels)
        {
            Draft.Channel = 0;
        }

        if (!Device.IsOutputTypeSupported(Draft.Channel, Draft.ChannelOutputType))
        {
            Draft.ChannelOutputType = Enum.GetValues<ChannelOutputType>().FirstOrDefault(t => Device.IsOutputTypeSupported(Draft.Channel, t));
        }
    }

    private void CopyFrom(ControllerAction a)
    {
        Draft.DeviceId = a.DeviceId;
        Draft.Channel = a.Channel;
        Draft.IsInvert = a.IsInvert;
        Draft.ChannelOutputType = a.ChannelOutputType;
        Draft.ButtonType = a.ButtonType;
        Draft.AxisType = a.AxisType;
        Draft.AxisCharacteristic = a.AxisCharacteristic;
        Draft.MaxOutputPercent = a.MaxOutputPercent;
        Draft.AxisActiveZonePercent = a.AxisActiveZonePercent;
        Draft.AxisDeadZonePercent = a.AxisDeadZonePercent;
        Draft.MaxServoAngle = a.MaxServoAngle;
        Draft.ServoBaseAngle = a.ServoBaseAngle;
        Draft.StepperAngle = a.StepperAngle;
        Draft.SequenceName = a.SequenceName;
        Draft.MacroId = a.MacroId;
        Draft.MacroChoice = a.MacroChoice;
    }
}
