// ChannelTestConfig: the servo / stepper parameters of the channel test page and the rules around them.
using System;
using System.Collections.Generic;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;

namespace BrickController2.Web.Services;

/// <summary>
/// Settings of one channel while it is tested by hand: the output type and the angles. The values are only used for
/// the test (they belong to a controller action of a creation when saved, like in the app).
/// </summary>
public sealed record ChannelTestConfig(
    ChannelOutputType OutputType,
    int MaxServoAngle = ControllerDefaults.DEFAULT_MAX_SERVO_ANGLE,
    int ServoBaseAngle = ControllerDefaults.DEFAULT_SERVO_BASE_ANGLE,
    int StepperAngle = ControllerDefaults.DEFAULT_STEPPER_ANGLE)
{
    /// <summary>
    /// Lowest and highest accepted angle in degrees.
    /// </summary>
    public const int MinAngle = 1;

    /// <summary>
    /// Highest accepted angle in degrees (a servo spans 180 degrees, a stepper may turn further).
    /// </summary>
    public const int MaxAngle = 360;

    /// <summary>
    /// The output types a channel test offers (the others need no setup).
    /// </summary>
    public static readonly IReadOnlyList<ChannelOutputType> TestableTypes = [ChannelOutputType.ServoMotor, ChannelOutputType.StepperMotor];

    /// <summary>
    /// The first testable type the channel supports, or null when it supports none.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="channel">The channel number.</param>
    public static ChannelOutputType? FirstSupported(Device device, int channel)
    {
        foreach (var type in TestableTypes)
        {
            if (device.IsOutputTypeSupported(channel, type))
            {
                return type;
            }
        }

        return null;
    }

    /// <summary>
    /// The configuration object the device's connect call takes.
    /// </summary>
    /// <param name="channel">The channel number.</param>
    public ChannelConfiguration ToConfiguration(int channel) => new()
    {
        Channel = channel,
        ChannelOutputType = OutputType,
        MaxServoAngle = MaxServoAngle,
        ServoBaseAngle = ServoBaseAngle,
        StepperAngle = StepperAngle,
    };

    /// <summary>
    /// Returns a copy with an angle clamped into the accepted range (typed values may be anything).
    /// </summary>
    /// <param name="value">The typed value.</param>
    public static int ClampAngle(int value) => Math.Clamp(value, MinAngle, MaxAngle);
}
