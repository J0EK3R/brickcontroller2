// Builds the Home Assistant device-based MQTT discovery configs (one JSON document per app / BC2 device).
using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Security.Cryptography;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Control;
using BrickController2.Mqtt.Play;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Everything the config builders need besides the device itself.
/// </summary>
/// <param name="DiscoveryPrefix">Discovery prefix of Home Assistant (default <c>homeassistant</c>).</param>
/// <param name="TopicPrefix">Topic prefix <c>P</c> of the MQTT contract (the topics the entities read).</param>
/// <param name="InstanceId">Stable id of this installation, root of every node and unique id.</param>
/// <param name="AppVersion">App version text.</param>
/// <param name="PublishValues">True when channel value topics exist (adds the channel sensors).</param>
/// <param name="AllowControl">True when control is allowed (adds the stop-all and refresh buttons and the "Active creation" sensor).</param>
/// <param name="MaxHoldSeconds">Maximum hold time: the duration the number and hold button entities of the play node ask for.</param>
/// <param name="Play">The played creation and profile; null when nothing is played or control is off (no play node).</param>
public sealed record DiscoveryContext(
    string DiscoveryPrefix,
    string TopicPrefix,
    string InstanceId,
    string AppVersion,
    bool PublishValues,
    bool AllowControl,
    int MaxHoldSeconds = MqttControlOptions.DefaultHoldSeconds,
    MqttPlayInfo? Play = null);

/// <summary>
/// Creates the discovery config documents (HA "device discovery": topic <c>&lt;dp&gt;/device/&lt;node&gt;/config</c>, needs Home Assistant
/// 2024.11 or newer). JSON is written with <see cref="Utf8JsonWriter"/> (no reflection, trim safe). The abbreviations of the
/// mandatory structure (<c>dev</c>, <c>o</c>, <c>cmps</c>, <c>p</c>) come from the Home Assistant documentation; component options
/// use their full names. Availability is set per component (not at the root) so the app's <c>online</c> sensor can stay
/// usable while the app is offline.
/// </summary>
public static class DiscoveryPayloads
{
    private const string ProjectUrl = "https://github.com/vicocz/brickcontroller2";
    private const string AppModel = "BrickController2 app";
    private static readonly string[] States = ["Disconnected", "Connecting", "Discovering", "Connected", "Disconnecting"];

    // Relaxed escaping keeps the Jinja templates readable ('|' and quotes stay as typed); the output is still valid JSON.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Config topic of a node.
    /// </summary>
    /// <param name="discoveryPrefix">Discovery prefix.</param>
    /// <param name="node">Node id.</param>
    public static string ConfigTopic(string discoveryPrefix, string node) => $"{discoveryPrefix}/device/{node}/config";

    /// <summary>
    /// Node id of the app device (the instance id).
    /// </summary>
    /// <param name="context">The context.</param>
    public static string AppNode(DiscoveryContext context) => context.InstanceId;

    /// <summary>
    /// Node id of a BC2 device: instance id, underscore and the topic id of the device.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="deviceId">The <c>Device.Id</c>.</param>
    public static string DeviceNode(DiscoveryContext context, string deviceId) => $"{context.InstanceId}_{MqttTopics.ToTopicId(deviceId)}";

    /// <summary>
    /// Node id of the play device: the entities of the profile that is played right now.
    /// </summary>
    /// <param name="context">The context.</param>
    public static string PlayNode(DiscoveryContext context) => $"{context.InstanceId}_play";

    /// <summary>
    /// Whether the play node exists: control is on, a creation is played and its profile uses at least one MQTT-capable input.
    /// </summary>
    /// <param name="context">The context.</param>
    public static bool HasPlayNode(DiscoveryContext context)
        => context.AllowControl && context.Play is { } play && play.Axes.Count + play.Buttons.Count > 0;

    /// <summary>
    /// Signature of the play node: the component-set signature plus a hash of the duration and the codes, so a node whose
    /// entities changed is cleared and published again (Home Assistant drops entities that vanished).
    /// </summary>
    /// <param name="context">The context.</param>
    public static string PlaySignature(DiscoveryContext context)
    {
        var play = context.Play;
        var text = $"{context.MaxHoldSeconds}|{string.Join(',', play?.Axes ?? [])}|{string.Join(',', play?.Buttons ?? [])}";
        return $"{Signature(context)}p{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16]}";
    }

    /// <summary>
    /// Component-set signature of the settings that add or remove components (<c>v1c0</c> = values on, control off).
    /// A node whose stored signature differs is cleared before it is published again, so Home Assistant drops the old components.
    /// </summary>
    /// <param name="context">The context.</param>
    public static string Signature(DiscoveryContext context) => $"v{(context.PublishValues ? 1 : 0)}c{(context.AllowControl ? 1 : 0)}";

    /// <summary>
    /// Display name of the app device: the part of the topic prefix after <c>bc2/</c> (the phone or PC name), else <c>BrickController2</c>.
    /// </summary>
    /// <param name="topicPrefix">Topic prefix <c>P</c>.</param>
    public static string AppDeviceName(string topicPrefix)
        => topicPrefix.StartsWith("bc2/", StringComparison.Ordinal) && topicPrefix.Length > 4 ? topicPrefix[4..] : "BrickController2";

    /// <summary>
    /// Config of the app device: online, version and device count sensors, plus the two buttons when control is allowed.
    /// </summary>
    /// <param name="context">The context.</param>
    public static string App(DiscoveryContext context)
        => Document(w =>
        {
            var node = AppNode(context);
            w.WriteStartObject("dev");
            w.WriteStartArray("ids");
            w.WriteStringValue(node);
            w.WriteEndArray();
            w.WriteString("name", AppDeviceName(context.TopicPrefix));
            w.WriteString("mf", "BrickController2");
            w.WriteString("mdl", AppModel);
            w.WriteString("sw", context.AppVersion);
            w.WriteEndObject();
            WriteOrigin(w, context);
            w.WriteNumber("qos", 1);
            w.WriteStartObject("cmps");

            // no availability: it is the sensor that shows the app is gone
            Begin(w, "online", "binary_sensor", node, "Online");
            w.WriteString("state_topic", $"{context.TopicPrefix}/status");
            w.WriteString("payload_on", "online");
            w.WriteString("payload_off", "offline");
            w.WriteString("device_class", "connectivity");
            w.WriteEndObject();

            Begin(w, "version", "sensor", node, "Version");
            WriteAvailability(w, context);
            w.WriteString("state_topic", $"{context.TopicPrefix}/info");
            w.WriteString("value_template", "{{ value_json.version }}");
            w.WriteString("entity_category", "diagnostic");
            w.WriteEndObject();

            Begin(w, "devices", "sensor", node, "Devices");
            WriteAvailability(w, context);
            w.WriteString("state_topic", $"{context.TopicPrefix}/devices");
            w.WriteString("value_template", "{{ value_json.devices | length }}");
            w.WriteString("entity_category", "diagnostic");
            w.WriteEndObject();

            if (context.AllowControl)
            {
                WriteButton(w, context, node, "stop_all", "Stop all", "stop");
                WriteButton(w, context, node, "refresh", "Refresh", "refresh");
                WriteActiveCreation(w, context, node);
            }

            w.WriteEndObject();
        });

    /// <summary>
    /// Config of the play device ("Active profile", linked to the app device): per axis a slider and per button a tap and a hold
    /// button. They only publish to the hold input topics, so they add no inbound topic and no subscription.
    /// </summary>
    /// <param name="context">The context; <see cref="DiscoveryContext.Play"/> must not be null.</param>
    public static string PlayDevice(DiscoveryContext context)
        => Document(w =>
        {
            var node = PlayNode(context);
            var play = context.Play!;
            w.WriteStartObject("dev");
            w.WriteStartArray("ids");
            w.WriteStringValue(node);
            w.WriteEndArray();
            w.WriteString("name", "Active profile");
            w.WriteString("mf", "BrickController2");
            w.WriteString("mdl", AppModel);
            w.WriteString("sw", context.AppVersion);
            w.WriteString("via_device", AppNode(context));
            w.WriteEndObject();
            WriteOrigin(w, context);
            w.WriteNumber("qos", 1);
            w.WriteStartObject("cmps");

            foreach (var code in play.Axes)
            {
                WriteAxisNumber(w, context, node, code);
            }

            foreach (var code in play.Buttons)
            {
                WriteHoldButton(w, context, node, $"tap_{code}", $"{code} tap", code, "0.2");
                WriteHoldButton(w, context, node, $"hold_{code}", $"{code} hold {context.MaxHoldSeconds} s", code, context.MaxHoldSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            w.WriteEndObject();
        });

    // Sensor with the played creation; the profile, axes and buttons are its attributes (same topic).
    private static void WriteActiveCreation(Utf8JsonWriter w, DiscoveryContext context, string node)
    {
        Begin(w, "creation", "sensor", node, "Active creation");
        WriteAvailability(w, context);
        w.WriteString("state_topic", $"{context.TopicPrefix}/play");
        w.WriteString("value_template", "{{ value_json.creation if value_json.active else 'none' }}");
        w.WriteString("json_attributes_topic", $"{context.TopicPrefix}/play");
        w.WriteEndObject();
    }

    // Slider -1..1 that sends a hold of the maximum hold time; 0 ends the hold at once. Optimistic: no state topic exists.
    private static void WriteAxisNumber(Utf8JsonWriter w, DiscoveryContext context, string node, string code)
    {
        Begin(w, $"axis_{code}", "number", node, $"{code} for {context.MaxHoldSeconds} s");
        WriteAvailability(w, context);
        w.WriteString("command_topic", $"{context.TopicPrefix}/input/{MqttControlOptions.ControllerNumber}/axis/{code}/hold");
        w.WriteString("command_template", $"{{\"value\": {{{{ value }}}}, \"seconds\": {context.MaxHoldSeconds}}}");
        w.WriteNumber("min", -1);
        w.WriteNumber("max", 1);
        w.WriteNumber("step", 0.05);
        w.WriteString("mode", "slider");
        w.WriteBoolean("optimistic", true);
        w.WriteEndObject();
    }

    // Button that publishes a hold of the given duration (seconds as JSON number text) for a profile button.
    private static void WriteHoldButton(Utf8JsonWriter w, DiscoveryContext context, string node, string key, string name, string code, string seconds)
    {
        Begin(w, key, "button", node, name);
        WriteAvailability(w, context);
        w.WriteString("command_topic", $"{context.TopicPrefix}/input/{MqttControlOptions.ControllerNumber}/button/{code}/hold");
        w.WriteString("payload_press", $"{{\"value\":1,\"seconds\":{seconds}}}");
        w.WriteEndObject();
    }

    /// <summary>
    /// Config of one BC2 device: connected, state, battery (when the device type has one) and the channel sensors
    /// (when values are published, disabled by default in Home Assistant).
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="device">The device.</param>
    public static string Device(DiscoveryContext context, Device device)
        => Document(w =>
        {
            var node = DeviceNode(context, device.Id);
            var tid = MqttTopics.ToTopicId(device.Id);
            var deviceTopic = $"{context.TopicPrefix}/device/{tid}";

            w.WriteStartObject("dev");
            w.WriteStartArray("ids");
            w.WriteStringValue(node);
            w.WriteEndArray();
            w.WriteString("name", device.Name);
            w.WriteString("mf", Manufacturer(device.DeviceType));
            w.WriteString("mdl", device.DeviceType.ToString());
            WriteIfNotEmpty(w, "sw", device.FirmwareVersion);
            WriteIfNotEmpty(w, "hw", device.HardwareVersion);
            w.WriteString("via_device", AppNode(context));
            w.WriteEndObject();
            WriteOrigin(w, context);
            w.WriteNumber("qos", 1);
            w.WriteStartObject("cmps");

            Begin(w, "connected", "binary_sensor", node, "Connected");
            WriteAvailability(w, context);
            w.WriteString("state_topic", $"{deviceTopic}/state");
            w.WriteString("value_template", "{{ 'ON' if value == 'Connected' else 'OFF' }}");
            w.WriteString("device_class", "connectivity");
            w.WriteEndObject();

            Begin(w, "state", "sensor", node, "State");
            WriteAvailability(w, context);
            w.WriteString("state_topic", $"{deviceTopic}/state");
            w.WriteString("device_class", "enum");
            w.WriteStartArray("options");
            foreach (var state in States)
            {
                w.WriteStringValue(state);
            }

            w.WriteEndArray();
            w.WriteString("entity_category", "diagnostic");
            w.WriteEndObject();

            WriteBattery(w, context, node, deviceTopic, device.BatteryVoltageSign);

            if (context.PublishValues)
            {
                for (var channel = 0; channel < device.NumberOfChannels; channel++)
                {
                    WriteChannel(w, context, node, deviceTopic, channel);
                }
            }

            w.WriteEndObject();
        });

    // Battery sensor; the unit decides the device class. Nothing for devices without a battery unit. An empty payload
    // (value unknown) becomes "unknown" in Home Assistant.
    private static void WriteBattery(Utf8JsonWriter w, DiscoveryContext context, string node, string deviceTopic, string unit)
    {
        if (unit.Length == 0)
        {
            return;
        }

        Begin(w, "battery", "sensor", node, "Battery");
        WriteAvailability(w, context);
        w.WriteString("state_topic", $"{deviceTopic}/battery");
        w.WriteString("value_template", "{{ value if value != '' else none }}");
        w.WriteString("unit_of_measurement", unit);
        if (unit == "V")
        {
            w.WriteString("device_class", "voltage");
        }
        else if (unit == "%")
        {
            w.WriteString("device_class", "battery");
        }

        w.WriteString("state_class", "measurement");
        w.WriteEndObject();
    }

    // One channel value sensor (topic channel/<n>, 0-based; the name counts from 1 like the app). Enabled by default
    // (no "enabled_by_default" key, the Home Assistant default is true).
    private static void WriteChannel(Utf8JsonWriter w, DiscoveryContext context, string node, string deviceTopic, int channel)
    {
        Begin(w, $"ch{channel}", "sensor", node, $"Channel {channel + 1}");
        WriteAvailability(w, context);
        w.WriteString("state_topic", $"{deviceTopic}/channel/{channel}");
        w.WriteString("state_class", "measurement");
        w.WriteEndObject();
    }

    // A button that publishes a fixed payload to cmd/<command> (the control feature ignores the payload text).
    private static void WriteButton(Utf8JsonWriter w, DiscoveryContext context, string node, string key, string name, string payload)
    {
        Begin(w, key, "button", node, name);
        WriteAvailability(w, context);
        w.WriteString("command_topic", $"{context.TopicPrefix}/cmd/{key}");
        w.WriteString("payload_press", payload);
        w.WriteEndObject();
    }

    // Starts a component object: key, platform ("p"), unique id and name. The caller writes the rest and ends the object.
    private static void Begin(Utf8JsonWriter w, string key, string platform, string node, string name)
    {
        w.WriteStartObject(key);
        w.WriteString("p", platform);
        w.WriteString("unique_id", $"{node}_{key}");
        w.WriteString("name", name);
    }

    // Availability follows the app's status topic (the Last Will turns it offline).
    private static void WriteAvailability(Utf8JsonWriter w, DiscoveryContext context)
    {
        w.WriteString("availability_topic", $"{context.TopicPrefix}/status");
        w.WriteString("payload_available", "online");
        w.WriteString("payload_not_available", "offline");
    }

    private static void WriteOrigin(Utf8JsonWriter w, DiscoveryContext context)
    {
        w.WriteStartObject("o");
        w.WriteString("name", "BrickController2");
        w.WriteString("sw", context.AppVersion);
        w.WriteString("url", ProjectUrl);
        w.WriteEndObject();
    }

    // The device shows "-" until a version is known: that counts as empty.
    private static void WriteIfNotEmpty(Utf8JsonWriter w, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && value != "-")
        {
            w.WriteString(name, value);
        }
    }

    // Manufacturer shown in HA; only brands that are certain, everything else is shown as the app.
    private static string Manufacturer(DeviceType type) => type switch
    {
        DeviceType.SBrick or DeviceType.SBrickLight => "SBrick",
        DeviceType.BuWizz or DeviceType.BuWizz2 or DeviceType.BuWizz3 => "BuWizz",
        DeviceType.Boost or DeviceType.PoweredUp or DeviceType.TechnicHub or DeviceType.DuploTrainHub or DeviceType.WeDo2
            or DeviceType.TechnicMove or DeviceType.RemoteControl => "LEGO",
        DeviceType.MK3 or DeviceType.MK3_8 or DeviceType.MK4 or DeviceType.MK5 or DeviceType.MK6 => "Mould King",
        DeviceType.CaDA_RaceCar => "CaDA",
        DeviceType.PfxBrick => "PFx Brick",
        DeviceType.CircuitCubes => "Circuit Cubes",
        _ => "BrickController2",
    };

    // Writes one JSON object (the callback fills the properties) and returns it as UTF-8 text without BOM.
    private static string Document(Action<Utf8JsonWriter> fill)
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
