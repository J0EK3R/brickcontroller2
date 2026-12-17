// Channel types of one MCP-owned connection (what connect_device was told).
using System.Collections.Generic;
using System.Linq;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Kind of an output channel.
/// </summary>
public enum ChannelKind
{
    /// <summary>
    /// Normal motor: value 0 stops it.
    /// </summary>
    Motor,

    /// <summary>
    /// Servo: value 0 is the centre position.
    /// </summary>
    Servo,
}

/// <summary>
/// Configuration of one channel as given to <c>connect_device</c>.
/// </summary>
/// <param name="Channel">Channel number.</param>
/// <param name="Kind">Motor or servo.</param>
/// <param name="MaxServoAngle">Servo range in degrees (servo only).</param>
/// <param name="ServoBaseAngle">Servo base angle in degrees (servo only).</param>
public sealed record ChannelSetup(int Channel, ChannelKind Kind, int MaxServoAngle, int ServoBaseAngle);

/// <summary>
/// The channel configurations of a connection. Channels that are not listed are motors.
/// </summary>
public sealed class ChannelPlan
{
    /// <summary>
    /// Default servo range of the app.
    /// </summary>
    public const int DefaultMaxServoAngle = 90;

    /// <summary>
    /// A plan without configurations (all channels are motors).
    /// </summary>
    public static ChannelPlan Empty { get; } = new([]);

    /// <summary>
    /// Creates the plan.
    /// </summary>
    /// <param name="channels">The configured channels.</param>
    public ChannelPlan(IReadOnlyList<ChannelSetup> channels)
    {
        Channels = channels;
    }

    /// <summary>
    /// The configured channels.
    /// </summary>
    public IReadOnlyList<ChannelSetup> Channels { get; }

    /// <summary>
    /// Whether the channel is a servo.
    /// </summary>
    /// <param name="channel">Channel number.</param>
    public bool IsServo(int channel) => Channels.Any(c => c.Channel == channel && c.Kind == ChannelKind.Servo);

    /// <summary>
    /// Converts the plan to the configurations the device expects.
    /// </summary>
    public IReadOnlyList<ChannelConfiguration> ToConfigurations() => Channels.Select(c => new ChannelConfiguration
    {
        Channel = c.Channel,
        ChannelOutputType = c.Kind == ChannelKind.Servo ? ChannelOutputType.ServoMotor : ChannelOutputType.NormalMotor,
        MaxServoAngle = c.MaxServoAngle,
        ServoBaseAngle = c.ServoBaseAngle,
    }).ToList();
}
