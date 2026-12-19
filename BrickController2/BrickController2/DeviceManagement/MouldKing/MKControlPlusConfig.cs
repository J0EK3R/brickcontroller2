using BrickController2.Settings;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// Limit settings of one channel, in raw encoder units of the module.
/// </summary>
/// <param name="Enabled">True if the limits are used for the channel.</param>
/// <param name="MinUnits">Negative limit (zero or negative).</param>
/// <param name="MaxUnits">Positive limit (zero or positive).</param>
internal readonly record struct MKControlPlusChannelLimit(bool Enabled, int MinUnits, int MaxUnits);

/// <summary>
/// Which parts of the configuration have to be sent to the module after a settings change.
/// </summary>
/// <param name="StallProtection">The stall protection (F) has to be sent.</param>
/// <param name="MotorStrength">The motor strength (b) has to be sent.</param>
/// <param name="LimitChannels">Channels whose limits (9) have to be sent.</param>
internal readonly record struct MKControlPlusConfigChanges(bool StallProtection, bool MotorStrength, IReadOnlyList<int> LimitChannels)
{
    /// <summary>
    /// True if nothing has to be sent.
    /// </summary>
    public bool IsEmpty => !StallProtection && !MotorStrength && LimitChannels.Count == 0;
}

/// <summary>
/// Immutable snapshot of the device settings of a Control Plus style hub (MKH4.0, MKH6.0). It is built from the stored settings and
/// replaced as a whole when a setting changes, so the output loop and the notification thread never see
/// half-updated values. The defaults reproduce the behaviour of the module without any settings.
/// </summary>
internal sealed class MKControlPlusConfig
{
    /// <summary>
    /// Leading digit of a channel in the speed message (T1n4) if the limits of the channel are enabled.
    /// The meaning of the digit in the module is unverified. If the opposite assignment turns out to be
    /// right, swap this and <see cref="LimitDisabledFlag"/> (one line each).
    /// </summary>
    internal const char LimitEnabledFlag = '1';

    /// <summary>
    /// Leading digit of a channel in the speed message (T1n4) if the limits of the channel are not enabled
    /// (normal operation).
    /// </summary>
    internal const char LimitDisabledFlag = '0';

    /// <summary>
    /// Limits with a smaller absolute value are treated as 0 by the module.
    /// </summary>
    internal const int MinLimitUnits = 1000;

    // ---- setting names, they are also the keys of the translations ----

    /// <summary>
    /// Setting name of the stall protection switch.
    /// </summary>
    internal const string StallProtectionName = "MKControlPlusStallProtection";

    /// <summary>
    /// Setting name of the speed of position moves (percent).
    /// </summary>
    internal const string MoveSpeedName = "MKControlPlusMoveSpeed";

    /// <summary>
    /// Setting name of the switch that enables sending the motor strength.
    /// </summary>
    internal const string MotorStrengthEnabledName = "MKControlPlusMotorStrengthEnabled";

    /// <summary>
    /// Setting name of the motor strength (percent).
    /// </summary>
    internal const string MotorStrengthName = "MKControlPlusMotorStrength";

    /// <summary>
    /// Setting name of the settings group that holds the motor strength settings.
    /// </summary>
    internal const string MotorStrengthGroupName = "MKControlPlusGroupMotorStrength";

    // ---- defaults, identical to the behaviour without settings ----

    /// <summary>
    /// Default of the stall protection: switched on.
    /// </summary>
    internal const bool DefaultStallProtection = true;

    /// <summary>
    /// Default speed of position moves in percent of the maximum speed.
    /// </summary>
    internal const float DefaultMoveSpeedPercent = 62.5f;

    /// <summary>
    /// Default of sending the motor strength: off, the module keeps its own value.
    /// </summary>
    internal const bool DefaultMotorStrengthEnabled = false;

    /// <summary>
    /// Default motor strength in percent.
    /// </summary>
    internal const float DefaultMotorStrengthPercent = 100f;

    /// <summary>
    /// Default of the limits of a channel: disabled.
    /// </summary>
    internal const bool DefaultLimitEnabled = false;

    /// <summary>
    /// Default limit (positive and negative) in percent of a revolution.
    /// </summary>
    internal const float DefaultLimitPercent = 17f;

    /// <summary>
    /// Default motor type of every channel.
    /// </summary>
    internal const MKControlPlusMotorType DefaultMotorType = MKControlPlusMotorType.XL;

    /// <summary>
    /// Name of the "limits enabled" setting of a channel (e.g. MKControlPlusLimitEnabledA).
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... 5 = F).</param>
    internal static string LimitEnabledName(int channel) => $"MKControlPlusLimitEnabled{ChannelLetter(channel)}";

    /// <summary>
    /// Name of the positive limit setting of a channel (e.g. MKControlPlusLimitMaxA).
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... 5 = F).</param>
    internal static string LimitMaxName(int channel) => $"MKControlPlusLimitMax{ChannelLetter(channel)}";

    /// <summary>
    /// Name of the negative limit setting of a channel (e.g. MKControlPlusLimitMinA).
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... 5 = F).</param>
    internal static string LimitMinName(int channel) => $"MKControlPlusLimitMin{ChannelLetter(channel)}";

    /// <summary>
    /// Name of the motor type setting of a channel (e.g. MKControlPlusMotorTypeA).
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... 5 = F).</param>
    internal static string MotorTypeName(int channel) => $"MKControlPlusMotorType{ChannelLetter(channel)}";

    /// <summary>
    /// Name of the settings group of a channel (e.g. MKControlPlusGroupLimitA).
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... 5 = F).</param>
    internal static string LimitGroupName(int channel) => $"MKControlPlusGroupLimit{ChannelLetter(channel)}";

    /// <summary>
    /// Port letter of a channel index (0 = A, 1 = B, ...).
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... 5 = F).</param>
    private static char ChannelLetter(int channel) => (char)('A' + channel);

    /// <summary>
    /// Creates a snapshot. Use <see cref="FromSettings"/>, the channel flags are derived from the limits here.
    /// </summary>
    /// <param name="stallProtection">True if the stall protection is on.</param>
    /// <param name="moveSpeed">Speed of position moves, 0..1.</param>
    /// <param name="motorStrengthEnabled">True if the motor strength is sent.</param>
    /// <param name="motorStrength">Motor strength in percent.</param>
    /// <param name="limits">Limits of each channel.</param>
    /// <param name="motorTypes">Motor type of each channel.</param>
    private MKControlPlusConfig(
        bool stallProtection,
        float moveSpeed,
        bool motorStrengthEnabled,
        int motorStrength,
        ImmutableArray<MKControlPlusChannelLimit> limits,
        ImmutableArray<MKControlPlusMotorType> motorTypes)
    {
        StallProtection = stallProtection;
        MoveSpeed = moveSpeed;
        MotorStrengthEnabled = motorStrengthEnabled;
        MotorStrength = motorStrength;
        Limits = limits;
        MotorTypes = motorTypes;
        ChannelFlags = limits.Select(limit => limit.Enabled ? LimitEnabledFlag : LimitDisabledFlag).ToImmutableArray();
    }

    /// <summary>
    /// True if the stall protection is switched on (F1), otherwise it is off (F0).
    /// </summary>
    public bool StallProtection { get; }

    /// <summary>
    /// Speed (0..1) of position moves.
    /// </summary>
    public float MoveSpeed { get; }

    /// <summary>
    /// True if the motor strength is sent to the module. Otherwise the module keeps what it has.
    /// </summary>
    public bool MotorStrengthEnabled { get; }

    /// <summary>
    /// Motor strength in percent (0..100), only used if <see cref="MotorStrengthEnabled"/> is true.
    /// </summary>
    public int MotorStrength { get; }

    /// <summary>
    /// Limit settings of each channel.
    /// </summary>
    public ImmutableArray<MKControlPlusChannelLimit> Limits { get; }

    /// <summary>
    /// Motor type of each channel.
    /// </summary>
    public ImmutableArray<MKControlPlusMotorType> MotorTypes { get; }

    /// <summary>
    /// Encoder units per degree of the motor connected to a channel.
    /// </summary>
    /// <param name="channel">Channel index (0 = A ... 5 = F).</param>
    public double UnitsPerDegree(int channel) => UnitsPerDegree(MotorTypes[channel]);

    /// <summary>
    /// Leading digit of each channel in the speed message (T1n4), derived from the limit settings.
    /// </summary>
    public ImmutableArray<char> ChannelFlags { get; }

    /// <summary>
    /// Builds a snapshot from stored settings. Missing settings get their default value,
    /// stored values of another representation (e.g. double or long from JSON) are converted.
    /// </summary>
    /// <param name="settings">Stored settings of the device, may be null.</param>
    /// <param name="channelCount">Number of motor ports of the hub (4 for the MKH4.0, 6 for the MKH6.0).</param>
    /// <returns>The configuration snapshot.</returns>
    internal static MKControlPlusConfig FromSettings(IEnumerable<NamedSetting> settings, int channelCount = 4)
    {
        // evaluate once, the lookups below walk the collection several times
        var list = settings?.ToList() ?? [];

        T Read<T>(string name, T defaultValue) => list.FirstOrDefault(s => s.Name == name).GetValue(defaultValue);

        // the motor type is read first, because the limit units depend on it
        var motorTypes = Enumerable.Range(0, channelCount)
            .Select(channel => Read(MotorTypeName(channel), DefaultMotorType))
            .ToImmutableArray();

        var limits = Enumerable.Range(0, channelCount)
            .Select(channel => new MKControlPlusChannelLimit(
                Read(LimitEnabledName(channel), DefaultLimitEnabled),
                -PercentToUnits(Read<Percent>(LimitMinName(channel), DefaultLimitPercent), motorTypes[channel]),
                PercentToUnits(Read<Percent>(LimitMaxName(channel), DefaultLimitPercent), motorTypes[channel])))
            .ToImmutableArray();

        return new MKControlPlusConfig(
            Read(StallProtectionName, DefaultStallProtection),
            PercentToMoveSpeed(Read<Percent>(MoveSpeedName, DefaultMoveSpeedPercent)),
            Read(MotorStrengthEnabledName, DefaultMotorStrengthEnabled),
            (int)Math.Round(Read<Percent>(MotorStrengthName, DefaultMotorStrengthPercent).Value),
            limits,
            motorTypes);
    }

    /// <summary>
    /// Encoder units per degree of a motor type (see <see cref="MKControlPlusMotorParameters"/>).
    /// </summary>
    /// <param name="type">Motor type.</param>
    internal static double UnitsPerDegree(MKControlPlusMotorType type) => MKControlPlusMotorParameters.For(type).UnitsPerDegree;

    /// <summary>
    /// Encoder units of one percent of a revolution of a motor type (XL: 5940, L/M: 3950, both exact).
    /// </summary>
    /// <param name="type">Motor type.</param>
    internal static double UnitsPerPercent(MKControlPlusMotorType type) => MKControlPlusMotorParameters.For(type).UnitsPerPercent;

    /// <summary>
    /// Converts a percentage of a revolution to encoder units (XL: 0..594000, L/M: 0..395000),
    /// values outside 0..100 are clamped.
    /// </summary>
    /// <param name="percent">Percentage of a revolution.</param>
    /// <param name="type">Motor type that defines the units per percent.</param>
    internal static int PercentToUnits(float percent, MKControlPlusMotorType type)
        => (int)Math.Round(Math.Clamp(percent, 0f, 100f) * UnitsPerPercent(type));

    /// <summary>
    /// Converts the move speed setting (percent) to the range 0..1, the minimum is 1 %.
    /// </summary>
    /// <param name="percent">Move speed setting in percent.</param>
    internal static float PercentToMoveSpeed(float percent)
        => Math.Clamp(percent, 1f, 100f) / 100f;

    /// <summary>
    /// Determines what has to be sent to the module to get from the old to the new configuration.
    /// Disabling the motor strength or a limit sends nothing, because the module keeps its state anyway.
    /// </summary>
    /// <param name="oldConfig">Configuration the module currently has.</param>
    /// <param name="newConfig">Configuration to be applied.</param>
    internal static MKControlPlusConfigChanges GetChanges(MKControlPlusConfig oldConfig, MKControlPlusConfig newConfig)
    {
        var stallProtection = oldConfig.StallProtection != newConfig.StallProtection;

        var motorStrength = newConfig.MotorStrengthEnabled
            && (!oldConfig.MotorStrengthEnabled || oldConfig.MotorStrength != newConfig.MotorStrength);

        var limitChannels = new List<int>();
        for (int channel = 0; channel < newConfig.Limits.Length; channel++)
        {
            var oldLimit = channel < oldConfig.Limits.Length ? oldConfig.Limits[channel] : default;
            var newLimit = newConfig.Limits[channel];

            // a changed motor type changes the units of the limits, so it is detected here as well
            if (newLimit.Enabled && oldLimit != newLimit)
            {
                limitChannels.Add(channel);
            }
        }

        return new MKControlPlusConfigChanges(stallProtection, motorStrength, limitChannels);
    }
}
