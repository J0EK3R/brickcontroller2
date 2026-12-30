// Plain data classes of the bundle format v1 (own DTOs, never the live app model) and its limits.
using System.Collections.Generic;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// Limits of a bundle. They keep a hostile or broken text from exhausting memory or the database; every limit has its own
/// error text that names the offending JSON path.
/// </summary>
public static class BundleLimits
{
    /// <summary>
    /// Largest bundle text in characters (2 MiB).
    /// </summary>
    public const int MaxTextChars = 2 * 1024 * 1024;

    /// <summary>
    /// Largest JSON nesting depth.
    /// </summary>
    public const int MaxDepth = 16;

    /// <summary>
    /// Largest number of creations in one bundle.
    /// </summary>
    public const int MaxCreations = 50;

    /// <summary>
    /// Largest number of sequences in one bundle.
    /// </summary>
    public const int MaxSequences = 200;

    /// <summary>
    /// Largest number of profiles in one creation.
    /// </summary>
    public const int MaxProfiles = 20;

    /// <summary>
    /// Largest number of events in one profile.
    /// </summary>
    public const int MaxEvents = 200;

    /// <summary>
    /// Largest number of actions in one event.
    /// </summary>
    public const int MaxActions = 64;

    /// <summary>
    /// Largest number of control points in one sequence.
    /// </summary>
    public const int MaxPoints = 500;

    /// <summary>
    /// Longest duration of one control point in milliseconds.
    /// </summary>
    public const int MaxPointDurationMs = 60_000;

    /// <summary>
    /// Longest total duration of a sequence in milliseconds (10 minutes).
    /// </summary>
    public const int MaxTotalDurationMs = 600_000;

    /// <summary>
    /// Longest name.
    /// </summary>
    public const int MaxNameChars = 100;

    /// <summary>
    /// Longest other string (ids, codes).
    /// </summary>
    public const int MaxStringChars = 200;

    /// <summary>
    /// Longest macro choice string.
    /// </summary>
    public const int MaxMacroChoiceChars = 500;
}

/// <summary>
/// The whole bundle: creations plus the sequences they reference.
/// </summary>
public sealed class Bundle
{
    /// <summary>
    /// The creations.
    /// </summary>
    public List<BundleCreation> Creations { get; } = [];

    /// <summary>
    /// The sequences.
    /// </summary>
    public List<BundleSequence> Sequences { get; } = [];
}

/// <summary>
/// One creation of a bundle.
/// </summary>
public sealed class BundleCreation
{
    /// <summary>
    /// Creation name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The controller profiles.
    /// </summary>
    public List<BundleProfile> Profiles { get; } = [];
}

/// <summary>
/// One controller profile.
/// </summary>
public sealed class BundleProfile
{
    /// <summary>
    /// Profile name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The controller events.
    /// </summary>
    public List<BundleEvent> Events { get; } = [];
}

/// <summary>
/// One controller event (a button or axis of a controller).
/// </summary>
public sealed class BundleEvent
{
    /// <summary>
    /// Controller id as the app stores it.
    /// </summary>
    public string ControllerId { get; set; } = string.Empty;

    /// <summary>
    /// <c>Button</c> or <c>Axis</c>.
    /// </summary>
    public string EventType { get; set; } = "Button";

    /// <summary>
    /// Event code as the app stores it.
    /// </summary>
    public string EventCode { get; set; } = string.Empty;

    /// <summary>
    /// The actions.
    /// </summary>
    public List<BundleAction> Actions { get; } = [];
}

/// <summary>
/// One controller action. Enums are carried by name.
/// </summary>
public sealed class BundleAction
{
    /// <summary>
    /// Device id (<c>Type#Address</c>).
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Channel, or -1 for a device level macro.
    /// </summary>
    public int Channel { get; set; }

    /// <summary>
    /// <c>NormalMotor</c>, <c>ServoMotor</c> or <c>StepperMotor</c>.
    /// </summary>
    public string Output { get; set; } = "NormalMotor";

    /// <summary>
    /// Whether the output is inverted.
    /// </summary>
    public bool Invert { get; set; }

    /// <summary>
    /// Name of the button type.
    /// </summary>
    public string Button { get; set; } = "Normal";

    /// <summary>
    /// Name of the axis type.
    /// </summary>
    public string Axis { get; set; } = "Normal";

    /// <summary>
    /// Name of the axis characteristic.
    /// </summary>
    public string Characteristic { get; set; } = "Linear";

    /// <summary>
    /// Maximum output in percent.
    /// </summary>
    public int MaxOutputPercent { get; set; }

    /// <summary>
    /// Active zone in percent (the model turns 0 into 100).
    /// </summary>
    public int ActiveZonePercent { get; set; } = 100;

    /// <summary>
    /// Dead zone in percent.
    /// </summary>
    public int DeadZonePercent { get; set; }

    /// <summary>
    /// Servo range in degrees.
    /// </summary>
    public int MaxServoAngle { get; set; }

    /// <summary>
    /// Servo base angle in degrees.
    /// </summary>
    public int ServoBaseAngle { get; set; }

    /// <summary>
    /// Stepper angle in degrees.
    /// </summary>
    public int StepperAngle { get; set; }

    /// <summary>
    /// Name of the referenced sequence (empty for none).
    /// </summary>
    public string Sequence { get; set; } = string.Empty;

    /// <summary>
    /// Macro id (empty for none).
    /// </summary>
    public string MacroId { get; set; } = string.Empty;

    /// <summary>
    /// Macro choice: null, string, bool, int or float.
    /// </summary>
    public object? MacroChoice { get; set; }
}

/// <summary>
/// One sequence of a bundle.
/// </summary>
public sealed class BundleSequence
{
    /// <summary>
    /// Sequence name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Whether the sequence repeats.
    /// </summary>
    public bool Loop { get; set; }

    /// <summary>
    /// Whether values are interpolated between points.
    /// </summary>
    public bool Interpolate { get; set; }

    /// <summary>
    /// The control points.
    /// </summary>
    public List<BundlePoint> Points { get; } = [];
}

/// <summary>
/// One control point.
/// </summary>
/// <param name="Value">Output value -1..1.</param>
/// <param name="DurationMs">Duration in milliseconds.</param>
public sealed record BundlePoint(double Value, int DurationMs);
