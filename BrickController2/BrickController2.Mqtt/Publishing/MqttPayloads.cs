// Payload formatting of the MQTT contract (plan 105, section 4.3): plain scalars and small JSON documents.
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BrickController2.DeviceManagement;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Creates the payload texts. JSON is written with <see cref="Utf8JsonWriter"/> (no reflection, trim safe);
/// numbers always use the invariant culture.
/// </summary>
public static class MqttPayloads
{
    /// <summary>
    /// Version of the payload formats; part of the info topic. A breaking format change increments it.
    /// </summary>
    public const int PayloadVersion = 1;

    /// <summary>
    /// Maximum length of a log message payload (characters).
    /// </summary>
    public const int MaxLogMessageLength = 2000;

    // Relaxed escaping keeps non-ASCII text readable; the output is still valid JSON.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Payload of the status topic.
    /// </summary>
    /// <param name="online">True for <c>online</c>, false for <c>offline</c>.</param>
    public static string Status(bool online) => online ? "online" : "offline";

    /// <summary>
    /// Formats a timestamp as ISO-8601 UTC with milliseconds.
    /// </summary>
    /// <param name="time">The time to format.</param>
    public static string Timestamp(DateTimeOffset time)
        => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Formats a number with at most three decimals using the invariant culture.
    /// </summary>
    /// <param name="value">The number.</param>
    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Extracts the battery value from the device's display text (<c>7.45</c>, <c>85</c>, <c>8.1 / 7.9</c>).
    /// Only the first number counts; <c>-</c> or empty text yields <see cref="string.Empty"/> which clears the retained topic.
    /// </summary>
    /// <param name="batteryText">The text of <c>Device.BatteryVoltage</c>.</param>
    public static string Battery(string? batteryText)
    {
        var first = (batteryText ?? string.Empty).Split([' ', '/'], StringSplitOptions.RemoveEmptyEntries);
        return first.Length > 0 && double.TryParse(first[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? Number(value)
            : string.Empty;
    }

    /// <summary>
    /// Payload of the application info topic.
    /// </summary>
    /// <param name="version">App version.</param>
    /// <param name="platform">Platform name (windows, android, ios).</param>
    /// <param name="clientId">MQTT client id.</param>
    /// <param name="started">Start time of the MQTT session.</param>
    /// <param name="logEnabled">Whether log lines are published.</param>
    /// <param name="flags">Feature flags of other blocks by name; <c>values</c>, <c>control</c> and <c>discovery</c> override their default false.</param>
    /// <param name="holdMaxSeconds">Maximum hold time of the hold input topics (seconds); written as <c>features.holdMaxSeconds</c> only when not null (control on).</param>
    public static string AppInfo(
        string version,
        string platform,
        string clientId,
        DateTimeOffset started,
        bool logEnabled,
        System.Collections.Generic.IReadOnlyDictionary<string, bool>? flags = null,
        int? holdMaxSeconds = null)
        => Json(w =>
        {
            w.WriteNumber("payloadVersion", PayloadVersion);
            w.WriteString("app", "BrickController2");
            w.WriteString("version", version);
            w.WriteString("platform", platform);
            w.WriteString("clientId", clientId);
            w.WriteString("started", Timestamp(started));
            w.WriteStartObject("features");
            w.WriteBoolean("log", logEnabled);
            w.WriteBoolean("values", Flag(flags, "values"));
            w.WriteBoolean("control", Flag(flags, "control"));
            w.WriteBoolean("discovery", Flag(flags, "discovery"));
            if (holdMaxSeconds is { } hold)
            {
                w.WriteNumber("holdMaxSeconds", hold);
            }

            w.WriteEndObject();
        });

    // State of a named feature flag; false when the flag is not registered.
    private static bool Flag(System.Collections.Generic.IReadOnlyDictionary<string, bool>? flags, string name)
        => flags is not null && flags.TryGetValue(name, out var enabled) && enabled;

    /// <summary>
    /// Payload of the device list topic.
    /// </summary>
    /// <param name="devices">The known devices.</param>
    public static string DeviceList(System.Collections.Generic.IEnumerable<Device> devices)
        => Json(w =>
        {
            w.WriteStartArray("devices");
            foreach (var device in devices)
            {
                w.WriteStartObject();
                w.WriteString("tid", MqttTopics.ToTopicId(device.Id));
                w.WriteString("id", device.Id);
                w.WriteString("name", device.Name);
                w.WriteString("type", device.DeviceType.ToString());
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });

    /// <summary>
    /// Payload of the info topic of one device.
    /// </summary>
    /// <param name="device">The device.</param>
    public static string DeviceInfo(Device device)
        => Json(w =>
        {
            w.WriteString("id", device.Id);
            w.WriteString("name", device.Name);
            w.WriteString("type", device.DeviceType.ToString());
            w.WriteString("address", device.Address);
            w.WriteString("firmware", device.FirmwareVersion);
            w.WriteString("hardware", device.HardwareVersion);
            w.WriteString("batteryUnit", device.BatteryVoltageSign);
            w.WriteNumber("channels", device.NumberOfChannels);
            w.WriteNumber("outputLevel", device.OutputLevel);
            w.WriteNumber("outputLevels", device.NumberOfOutputLevels);
            w.WriteBoolean("supportsMacros", device.SupportsMacros);
        });

    /// <summary>
    /// Payload of one log line.
    /// </summary>
    /// <param name="time">Time of the message.</param>
    /// <param name="levelName">Level topic name (debug, info, warn, error).</param>
    /// <param name="source"><c>log</c> or the ILogger category.</param>
    /// <param name="message">The message; cut at <see cref="MaxLogMessageLength"/> characters.</param>
    /// <param name="exception">Optional exception; only <c>Type: message</c> is published, never the stack trace.</param>
    public static string LogLine(DateTimeOffset time, string levelName, string source, string message, Exception? exception)
        => Json(w =>
        {
            w.WriteString("ts", Timestamp(time));
            w.WriteString("level", levelName);
            w.WriteString("source", source);
            w.WriteString("message", Truncate(message, MaxLogMessageLength));
            if (exception is null)
            {
                w.WriteNull("exception");
            }
            else
            {
                w.WriteString("exception", Truncate($"{exception.GetType().Name}: {exception.Message}", MaxLogMessageLength));
            }
        });

    /// <summary>
    /// Name of the log topic level of a Microsoft.Extensions.Logging level.
    /// </summary>
    /// <param name="level">The level.</param>
    public static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Warning => "warn",
        LogLevel.Error or LogLevel.Critical => "error",
        LogLevel.Information => "info",
        _ => "debug", // Trace and Debug
    };

    /// <summary>
    /// QoS of a log topic: 1 for warn and error, 0 for the rest.
    /// </summary>
    /// <param name="level">The level.</param>
    public static int LogQos(LogLevel level) => level >= LogLevel.Warning ? 1 : 0;

    // Cuts the text; a surrogate pair is never split because the JSON writer rejects lone surrogates.
    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        return char.IsHighSurrogate(text[maxLength - 1]) ? text[..(maxLength - 1)] : text[..maxLength];
    }

    /// <summary>
    /// Most creations (and, per creation, profiles) listed on the creations topic.
    /// </summary>
    public const int MaxCreations = 200;

    /// <summary>
    /// Most profiles listed per creation.
    /// </summary>
    public const int MaxProfiles = 50;

    /// <summary>
    /// Payload of the creations topic: names of the creations with the names of their profiles (plain text, duplicates as they are).
    /// </summary>
    /// <param name="creations">The creations in app order.</param>
    public static string Creations(System.Collections.Generic.IEnumerable<(string Name, System.Collections.Generic.IReadOnlyList<string> Profiles)> creations)
        => Json(w =>
        {
            w.WriteNumber("payloadVersion", PayloadVersion);
            w.WriteStartArray("creations");
            foreach (var (name, profiles) in creations.Take(MaxCreations))
            {
                w.WriteStartObject();
                w.WriteString("name", name);
                w.WriteStartArray("profiles");
                foreach (var profile in profiles.Take(MaxProfiles))
                {
                    w.WriteStringValue(profile);
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });

    /// <summary>
    /// Payload of the play topic: the played creation and profile with the inputs the profile uses, or <c>active:false</c>.
    /// </summary>
    /// <param name="play">What is played; null when no creation is open on a Play page.</param>
    public static string Play(Play.MqttPlayInfo? play)
        => Json(w =>
        {
            w.WriteNumber("payloadVersion", PayloadVersion);
            w.WriteBoolean("active", play is not null);
            if (play is null)
            {
                return;
            }

            w.WriteString("creation", play.Creation);
            w.WriteString("profile", play.Profile);
            w.WriteStartArray("axes");
            foreach (var axis in play.Axes)
            {
                w.WriteStringValue(axis);
            }

            w.WriteEndArray();
            w.WriteStartArray("buttons");
            foreach (var button in play.Buttons)
            {
                w.WriteStringValue(button);
            }

            w.WriteEndArray();
        });

    // Writes one JSON object (the callback fills the properties) and returns it as UTF-8 text without BOM.
    private static string Json(Action<Utf8JsonWriter> fill)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            fill(writer);
            writer.WriteEndObject();
        }

        return new UTF8Encoding(false).GetString(stream.ToArray());
    }
}
