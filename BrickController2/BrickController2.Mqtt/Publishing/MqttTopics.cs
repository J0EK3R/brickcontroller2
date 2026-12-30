// Topic names of the MQTT contract (plan 105, section 4): prefix validation, device topic ids and topic builders.
using System;
using System.Text;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Builds the topics below the configurable prefix <c>P</c>. The prefix is set when the client starts and
/// read by the publishers whenever they create a topic, so one singleton serves the whole block.
/// </summary>
public sealed class MqttTopics
{
    /// <summary>
    /// Prefix used before the client service configured one.
    /// </summary>
    public const string FallbackPrefix = "bc2/device";

    private volatile string _prefix = FallbackPrefix;

    /// <summary>
    /// The current prefix without a trailing slash.
    /// </summary>
    public string Prefix => _prefix;

    /// <summary>
    /// Topic of the online/offline status (also the Last Will topic).
    /// </summary>
    public string Status => $"{_prefix}/status";

    /// <summary>
    /// Topic of the application information (JSON).
    /// </summary>
    public string Info => $"{_prefix}/info";

    /// <summary>
    /// Topic of the device list (JSON).
    /// </summary>
    public string Devices => $"{_prefix}/devices";

    /// <summary>
    /// Topic of the list of creations with their profiles (JSON, only while control is allowed).
    /// </summary>
    public string Creations => $"{_prefix}/creations";

    /// <summary>
    /// Topic of the currently played creation and profile (JSON, only while control is allowed).
    /// </summary>
    public string Play => $"{_prefix}/play";

    /// <summary>
    /// Sets the prefix (normalized: trailing slashes removed).
    /// </summary>
    /// <param name="prefix">A prefix that passed <see cref="IsValidPrefix"/>.</param>
    public void SetPrefix(string prefix) => _prefix = Normalize(prefix);

    /// <summary>
    /// Creates a topic builder for another prefix than the one of the session (used to clear the topics of an old prefix).
    /// </summary>
    /// <param name="prefix">The prefix.</param>
    public static MqttTopics ForPrefix(string prefix)
    {
        var topics = new MqttTopics();
        topics.SetPrefix(prefix);
        return topics;
    }

    /// <summary>
    /// Topic of the connection state of one device.
    /// </summary>
    /// <param name="tid">Topic id of the device, see <see cref="ToTopicId"/>.</param>
    public string DeviceState(string tid) => $"{_prefix}/device/{tid}/state";

    /// <summary>
    /// Topic of the battery value of one device.
    /// </summary>
    /// <param name="tid">Topic id of the device.</param>
    public string DeviceBattery(string tid) => $"{_prefix}/device/{tid}/battery";

    /// <summary>
    /// Topic of the internal device type name (enum name, e.g. <c>MK4</c>) of one device.
    /// </summary>
    /// <param name="tid">Topic id of the device.</param>
    public string DeviceType(string tid) => $"{_prefix}/device/{tid}/type";

    /// <summary>
    /// Topic of the static information (JSON) of one device.
    /// </summary>
    /// <param name="tid">Topic id of the device.</param>
    public string DeviceInfo(string tid) => $"{_prefix}/device/{tid}/info";

    /// <summary>
    /// Topic of the log lines of one level.
    /// </summary>
    /// <param name="level">One of debug, info, warn, error.</param>
    public string Log(string level) => $"{_prefix}/log/{level}";

    /// <summary>
    /// Removes trailing slashes from a prefix.
    /// </summary>
    /// <param name="prefix">The prefix as typed.</param>
    public static string Normalize(string prefix) => prefix.Trim().TrimEnd('/');

    /// <summary>
    /// Whether a prefix is usable: not empty, no wildcards, not starting with a slash, no empty levels.
    /// A trailing slash is tolerated (it is removed by <see cref="Normalize"/>).
    /// </summary>
    /// <param name="prefix">The prefix as typed.</param>
    public static bool IsValidPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return false;
        }

        var normalized = Normalize(prefix);
        return normalized.Length > 0
            && !normalized.StartsWith('/')
            && !normalized.Contains("//", StringComparison.Ordinal)
            && normalized.IndexOfAny(['+', '#', '\0']) < 0
            && Encoding.UTF8.GetByteCount(normalized) <= 200;
    }

    /// <summary>
    /// Default prefix <c>bc2/&lt;sanitized device name&gt;</c>.
    /// </summary>
    /// <param name="deviceName">Name of the phone or PC.</param>
    public static string DefaultPrefix(string deviceName) => $"bc2/{SanitizeName(deviceName)}";

    /// <summary>
    /// Lower-cases a name and reduces it to <c>[a-z0-9-]</c> (runs of other characters become one dash).
    /// </summary>
    /// <param name="name">Any name.</param>
    /// <returns>The sanitized name, <c>device</c> when nothing is left.</returns>
    public static string SanitizeName(string? name)
    {
        var builder = new StringBuilder();
        foreach (var c in (name ?? string.Empty).ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var result = builder.ToString().Trim('-');
        return result.Length == 0 ? "device" : result;
    }

    /// <summary>
    /// Topic id of a device: <c>#</c> becomes <c>_</c>, <c>:</c> is removed, everything outside
    /// <c>[a-z0-9_-]</c> becomes <c>-</c> (<c>MK6#AA:BB:CC</c> gives <c>mk6_aabbcc</c>).
    /// </summary>
    /// <param name="deviceId">The <c>Device.Id</c>.</param>
    public static string ToTopicId(string deviceId)
    {
        var builder = new StringBuilder(deviceId.Length);
        foreach (var c in deviceId.ToLowerInvariant())
        {
            switch (c)
            {
                case ':':
                    break;
                case '#':
                    builder.Append('_');
                    break;
                case (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-':
                    builder.Append(c);
                    break;
                default:
                    builder.Append('-');
                    break;
            }
        }

        return builder.ToString();
    }
}
