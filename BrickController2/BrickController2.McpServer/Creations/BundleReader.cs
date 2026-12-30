// Text/JSON to Bundle: format detection, parsing, and the structural validation that runs before any write.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrickController2.CreationManagement;
using BrickController2.McpServer.Control;
using BrickController2.PlatformServices.InputDevice;
using Newtonsoft.Json;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// What was read.
/// </summary>
/// <param name="Bundle">The bundle (always the same shape, whatever the input was).</param>
/// <param name="Source">Detected input: <c>bundle</c>, <c>share-wrapper</c>, <c>app-creation</c> or <c>app-sequence</c>.</param>
/// <param name="Warnings">Non-fatal findings (unknown properties).</param>
public sealed record BundleReadResult(Bundle Bundle, string Source, IReadOnlyList<string> Warnings);

/// <summary>
/// Reads bundles. Detection, first match wins: (1) <c>format == "bc2-bundle"</c>; (2) the app share wrapper
/// <c>{"ct":"bc2c"|"bc2s","p":{...}}</c> (a string <c>p</c> is the compact gzip form and refused); (3) the app single creation
/// JSON (root has <c>ControllerProfiles</c>); (4) the app single sequence JSON (root has <c>ControlPoints</c>); (5) anything
/// else is <c>invalid_bundle</c>. The app forms are deserialized with Newtonsoft (they are what the app writes) under strict
/// settings and then converted to the DTOs, so the rest of the pipeline sees one shape. Nothing is written here.
/// </summary>
public static class BundleReader
{
    private static readonly string[] BundleKeys = ["format", "version", "exportedAt", "creations", "sequences"];
    private static readonly string[] CreationKeys = ["name", "profiles"];
    private static readonly string[] ProfileKeys = ["name", "events"];
    private static readonly string[] EventKeys = ["controllerId", "eventType", "eventCode", "actions"];
    private static readonly string[] ActionKeys =
    [
        "deviceId", "channel", "output", "invert", "button", "axis", "characteristic", "maxOutputPercent", "activeZonePercent", "deadZonePercent",
        "maxServoAngle", "servoBaseAngle", "stepperAngle", "sequence", "macroId", "macroChoice",
    ];

    private static readonly string[] SequenceKeys = ["name", "loop", "interpolate", "controlPoints"];
    private static readonly string[] PointKeys = ["value", "durationMs"];

    /// <summary>
    /// Reads a bundle from a text.
    /// </summary>
    /// <param name="text">The text.</param>
    public static BundleReadResult ReadText(string text)
    {
        if (text.Length > BundleLimits.MaxTextChars)
        {
            throw ControlErrors.Make(ControlErrors.BundleTooLarge, $"The text has {text.Length} characters; the limit is {BundleLimits.MaxTextChars}.");
        }

        try
        {
            return Read(JsonNode.Parse(text, null, new JsonDocumentOptions { MaxDepth = BundleLimits.MaxDepth }), text);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, $"The text is not valid JSON or is nested deeper than {BundleLimits.MaxDepth} levels ({ex.Message}).");
        }
    }

    /// <summary>
    /// Reads a bundle from a JSON object that came as a tool argument.
    /// </summary>
    /// <param name="node">The object.</param>
    public static BundleReadResult ReadObject(JsonObject node)
    {
        var text = node.ToJsonString();
        if (text.Length > BundleLimits.MaxTextChars)
        {
            throw ControlErrors.Make(ControlErrors.BundleTooLarge, $"The bundle has {text.Length} characters; the limit is {BundleLimits.MaxTextChars}.");
        }

        return Depth(node) > BundleLimits.MaxDepth
            ? throw ControlErrors.Make(ControlErrors.InvalidBundle, $"The bundle is nested deeper than {BundleLimits.MaxDepth} levels.")
            : Read(node, text);
    }

    private static BundleReadResult Read(JsonNode? root, string text)
    {
        if (root is not JsonObject obj)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, "$: the input must be a JSON object.");
        }

        var warnings = new List<string>();
        Bundle bundle;
        string source;
        if (obj.ContainsKey("format"))
        {
            bundle = ParseBundle(obj, warnings);
            source = "bundle";
        }
        else if (obj.ContainsKey("ct") && obj.ContainsKey("p"))
        {
            (bundle, source) = ParseWrapper(obj);
        }
        else if (obj.ContainsKey("ControllerProfiles"))
        {
            bundle = FromAppCreation(Deserialize<Creation>(text));
            source = "app-creation";
        }
        else if (obj.ContainsKey("ControlPoints"))
        {
            bundle = FromAppSequence(Deserialize<Sequence>(text));
            source = "app-sequence";
        }
        else
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, "$: not a bc2-bundle (property 'format' is missing) and not an app creation, sequence or share wrapper.");
        }

        Validate(bundle);
        return new BundleReadResult(bundle, source, warnings);
    }

    // ---- app formats ------------------------------------------------------------------------------------------------------

    private static (Bundle, string) ParseWrapper(JsonObject obj)
    {
        var type = obj["ct"] is JsonValue ctValue && ctValue.TryGetValue<string>(out var ct) ? ct : null;
        var payload = obj["p"];
        if (payload is JsonValue)
        {
            throw ControlErrors.Make(ControlErrors.UnsupportedFormat, "The compact (gzip) share string is not supported; export the creation as plain JSON in the app or use a bc2-bundle.");
        }

        if (payload is not JsonObject payloadObject)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, "$.p: the share payload must be an object.");
        }

        var text = payloadObject.ToJsonString();
        return type switch
        {
            "bc2c" => (FromAppCreation(Deserialize<Creation>(text)), "share-wrapper"),
            "bc2s" => (FromAppSequence(Deserialize<Sequence>(text)), "share-wrapper"),
            _ => throw ControlErrors.Make(ControlErrors.InvalidBundle, $"$.ct: unknown content type '{type}' (expected bc2c or bc2s)."),
        };
    }

    // Strict settings: no type names from the text, bounded depth, every error collected and fatal.
    private static T Deserialize<T>(string text) where T : class
    {
        var errors = new List<string>();
        var settings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            MaxDepth = BundleLimits.MaxDepth,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            Error = (_, args) =>
            {
                errors.Add($"{args.ErrorContext.Path}: {args.ErrorContext.Error.Message}");
                args.ErrorContext.Handled = true;
            },
        };
        T? model;
        try
        {
            model = JsonConvert.DeserializeObject<T>(text, settings);
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidCastException or FormatException)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, $"The app JSON could not be read: {ex.Message}");
        }

        return errors.Count > 0 || model is null
            ? throw ControlErrors.Make(ControlErrors.InvalidBundle, $"The app JSON could not be read: {(errors.Count > 0 ? errors[0] : "empty")}")
            : model;
    }

    private static Bundle FromAppCreation(Creation creation)
    {
        var bundle = new Bundle();
        bundle.Creations.Add(ModelMapper.FromModel(creation));
        return bundle;
    }

    private static Bundle FromAppSequence(Sequence sequence)
    {
        var bundle = new Bundle();
        bundle.Sequences.Add(ModelMapper.FromModel(sequence));
        return bundle;
    }

    // ---- bundle format ----------------------------------------------------------------------------------------------------

    private static Bundle ParseBundle(JsonObject root, List<string> warnings)
    {
        if (root["format"] is not JsonValue format || !format.TryGetValue<string>(out var formatName) || formatName != BundleWriter.Format)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, $"$.format: expected \"{BundleWriter.Format}\".");
        }

        var version = Int(root, "version", "$", required: true);
        if (version > BundleWriter.Version)
        {
            throw ControlErrors.Make(ControlErrors.UnsupportedVersion, $"The bundle has version {version}; this server reads up to {BundleWriter.Version}.");
        }

        if (version < 1)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, "$.version: must be 1 or greater.");
        }

        Known(root, "$", BundleKeys, warnings);
        var bundle = new Bundle();
        foreach (var (item, path) in Items(root, "creations", "$"))
        {
            bundle.Creations.Add(ParseCreation(item, path, warnings));
        }

        foreach (var (item, path) in Items(root, "sequences", "$"))
        {
            bundle.Sequences.Add(ParseSequence(item, path, warnings));
        }

        return bundle;
    }

    private static BundleCreation ParseCreation(JsonObject node, string path, List<string> warnings)
    {
        Known(node, path, CreationKeys, warnings);
        var creation = new BundleCreation { Name = Str(node, "name", path, required: true) };
        foreach (var (profileNode, profilePath) in Items(node, "profiles", path))
        {
            Known(profileNode, profilePath, ProfileKeys, warnings);
            var profile = new BundleProfile { Name = Str(profileNode, "name", profilePath, required: true) };
            foreach (var (eventNode, eventPath) in Items(profileNode, "events", profilePath))
            {
                Known(eventNode, eventPath, EventKeys, warnings);
                var controllerEvent = new BundleEvent
                {
                    ControllerId = Str(eventNode, "controllerId", eventPath),
                    EventType = Str(eventNode, "eventType", eventPath, required: true),
                    EventCode = Str(eventNode, "eventCode", eventPath),
                };
                foreach (var (actionNode, actionPath) in Items(eventNode, "actions", eventPath))
                {
                    controllerEvent.Actions.Add(ParseAction(actionNode, actionPath, warnings));
                }

                profile.Events.Add(controllerEvent);
            }

            creation.Profiles.Add(profile);
        }

        return creation;
    }

    private static BundleAction ParseAction(JsonObject node, string path, List<string> warnings)
    {
        Known(node, path, ActionKeys, warnings);
        return new BundleAction
        {
            DeviceId = Str(node, "deviceId", path, required: true),
            Channel = Int(node, "channel", path, required: true),
            Output = Str(node, "output", path, def: "NormalMotor"),
            Invert = Bool(node, "invert", path),
            Button = Str(node, "button", path, def: "Normal"),
            Axis = Str(node, "axis", path, def: "Normal"),
            Characteristic = Str(node, "characteristic", path, def: "Linear"),
            MaxOutputPercent = Int(node, "maxOutputPercent", path),
            ActiveZonePercent = Int(node, "activeZonePercent", path, def: 100),
            DeadZonePercent = Int(node, "deadZonePercent", path),
            MaxServoAngle = Int(node, "maxServoAngle", path),
            ServoBaseAngle = Int(node, "servoBaseAngle", path),
            StepperAngle = Int(node, "stepperAngle", path),
            Sequence = Str(node, "sequence", path),
            MacroId = Str(node, "macroId", path),
            MacroChoice = Choice(node, path),
        };
    }

    private static BundleSequence ParseSequence(JsonObject node, string path, List<string> warnings)
    {
        Known(node, path, SequenceKeys, warnings);
        var sequence = new BundleSequence { Name = Str(node, "name", path, required: true), Loop = Bool(node, "loop", path), Interpolate = Bool(node, "interpolate", path) };
        foreach (var (pointNode, pointPath) in Items(node, "controlPoints", path))
        {
            Known(pointNode, pointPath, PointKeys, warnings);
            sequence.Points.Add(new BundlePoint(Num(pointNode, "value", pointPath), Int(pointNode, "durationMs", pointPath, required: true)));
        }

        return sequence;
    }

    // ---- typed access with JSON paths ------------------------------------------------------------------------------------

    private static IEnumerable<(JsonObject Node, string Path)> Items(JsonObject parent, string key, string path)
    {
        var node = parent[key];
        if (node is null)
        {
            yield break;
        }

        if (node is not JsonArray array)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}: must be an array.");
        }

        // Counts are limited before the items are walked, so a huge array is refused cheaply.
        var limit = key switch
        {
            "creations" => BundleLimits.MaxCreations,
            "sequences" => BundleLimits.MaxSequences,
            "profiles" => BundleLimits.MaxProfiles,
            "events" => BundleLimits.MaxEvents,
            "actions" => BundleLimits.MaxActions,
            _ => BundleLimits.MaxPoints,
        };
        if (array.Count > limit)
        {
            throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}.{key}: {array.Count} items, the limit is {limit}.");
        }

        for (var i = 0; i < array.Count; i++)
        {
            yield return array[i] is JsonObject item
                ? (item, $"{path}.{key}[{i}]")
                : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}[{i}]: must be an object.");
        }
    }

    private static string Str(JsonObject node, string key, string path, bool required = false, string def = "")
    {
        var value = node[key];
        if (value is null)
        {
            return required ? throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}: is required.") : def;
        }

        return value is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}: must be a string.");
    }

    private static bool Bool(JsonObject node, string key, string path)
    {
        var value = node[key];
        return value is null ? false
            : value is JsonValue v && v.TryGetValue<bool>(out var b) ? b
            : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}: must be true or false.");
    }

    private static int Int(JsonObject node, string key, string path, bool required = false, int def = 0)
    {
        var value = node[key];
        if (value is null)
        {
            return required ? throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}: is required.") : def;
        }

        return value is JsonValue v && TryNumber(v, out var d) && d == Math.Floor(d) && Math.Abs(d) <= int.MaxValue
            ? (int)d
            : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}: must be an integer.");
    }

    private static double Num(JsonObject node, string key, string path)
    {
        var value = node[key];
        return value is JsonValue v && TryNumber(v, out var d) && double.IsFinite(d)
            ? d
            : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{key}: must be a number.");
    }

    // The macro choice is a JSON scalar: null, string, boolean or number.
    private static object? Choice(JsonObject node, string path)
    {
        var value = node["macroChoice"];
        if (value is null)
        {
            return null;
        }

        if (value is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s))
            {
                return s;
            }

            if (v.TryGetValue<bool>(out var b))
            {
                return b;
            }

            if (TryNumber(v, out var d) && double.IsFinite(d))
            {
                // A number without fraction or exponent that fits is an integer choice, any other number a float choice.
                var isInteger = !v.ToJsonString().AsSpan().ContainsAny('.', 'e', 'E') && Math.Abs(d) <= int.MaxValue;
                return isInteger ? (int)d : (float)d;
            }
        }

        throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.macroChoice: must be a string, a boolean, a number or null.");
    }

    // JsonValue keeps the CLR type it was created with (int, long, double), so numbers are read through their JSON text.
    private static bool TryNumber(JsonValue value, out double number)
    {
        number = 0;
        return value.GetValueKind() == JsonValueKind.Number && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    // Unknown properties are ignored with a warning, so newer bundles stay readable.
    private static void Known(JsonObject node, string path, string[] known, List<string> warnings)
    {
        foreach (var property in node.Where(p => !known.Contains(p.Key, StringComparer.Ordinal)))
        {
            warnings.Add($"{path}.{property.Key}: unknown property ignored.");
        }
    }

    private static int Depth(JsonNode? node) => node switch
    {
        JsonObject o => 1 + o.Select(p => Depth(p.Value)).DefaultIfEmpty(0).Max(),
        JsonArray a => 1 + a.Select(Depth).DefaultIfEmpty(0).Max(),
        _ => 0,
    };

    // ---- structural validation -------------------------------------------------------------------------------------------

    /// <summary>
    /// Structural validation of a bundle: counts, names, enum names, ranges, duplicate names and duplicate action bindings.
    /// Everything that could make a write fail or lose data is checked here, before the first write.
    /// </summary>
    /// <param name="bundle">The bundle (names are trimmed in place).</param>
    public static void Validate(Bundle bundle)
    {
        if (bundle.Creations.Count > BundleLimits.MaxCreations || bundle.Sequences.Count > BundleLimits.MaxSequences)
        {
            throw ControlErrors.Make(ControlErrors.LimitExceeded, $"At most {BundleLimits.MaxCreations} creations and {BundleLimits.MaxSequences} sequences per bundle.");
        }

        for (var i = 0; i < bundle.Creations.Count; i++)
        {
            ValidateCreation(bundle.Creations[i], $"creations[{i}]");
        }

        for (var i = 0; i < bundle.Sequences.Count; i++)
        {
            ValidateSequence(bundle.Sequences[i], $"sequences[{i}]");
        }

        RequireDistinct(bundle.Creations.Select(c => c.Name), "creation");
        RequireDistinct(bundle.Sequences.Select(s => s.Name), "sequence");
    }

    private static void ValidateCreation(BundleCreation creation, string path)
    {
        creation.Name = NameResolver.Clean(creation.Name, $"{path}.name");
        if (creation.Profiles.Count > BundleLimits.MaxProfiles)
        {
            throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}.profiles: more than {BundleLimits.MaxProfiles} profiles.");
        }

        for (var p = 0; p < creation.Profiles.Count; p++)
        {
            var profile = creation.Profiles[p];
            var profilePath = $"{path}.profiles[{p}]";
            profile.Name = NameResolver.Clean(profile.Name, $"{profilePath}.name");
            for (var e = 0; e < profile.Events.Count; e++)
            {
                ValidateEvent(profile.Events[e], $"{profilePath}.events[{e}]");
            }
        }

        RequireDistinct(creation.Profiles.Select(p => p.Name), $"profile of creation '{creation.Name}'");
    }

    private static void ValidateEvent(BundleEvent controllerEvent, string path)
    {
        Text(controllerEvent.ControllerId, $"{path}.controllerId", BundleLimits.MaxStringChars);
        Text(controllerEvent.EventCode, $"{path}.eventCode", BundleLimits.MaxStringChars);
        EnumName<InputDeviceEventType>(controllerEvent.EventType, $"{path}.eventType");
        var bindings = new HashSet<(string, int, string)>();
        for (var a = 0; a < controllerEvent.Actions.Count; a++)
        {
            var action = controllerEvent.Actions[a];
            var actionPath = $"{path}.actions[{a}]";
            ValidateAction(action, actionPath);

            // The rename cascade of the app deletes an action that has the binding of another one (pitfall of UpdateSequenceAsync),
            // so such a pair is refused up front. A device level macro (channel -1) is bound by device and macro id.
            if (!bindings.Add((action.DeviceId, action.Channel, action.Channel == ControllerAction.NoChannel ? action.MacroId : string.Empty)))
            {
                throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{actionPath}: another action of this event is bound to the same device and channel.");
            }
        }
    }

    private static void ValidateAction(BundleAction action, string path)
    {
        if (string.IsNullOrEmpty(action.DeviceId))
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.deviceId: must not be empty.");
        }

        Text(action.DeviceId, $"{path}.deviceId", BundleLimits.MaxStringChars);
        Text(action.Sequence, $"{path}.sequence", BundleLimits.MaxStringChars);
        Text(action.MacroId, $"{path}.macroId", BundleLimits.MaxStringChars);
        if (action.MacroChoice is string choice && choice.Length > BundleLimits.MaxMacroChoiceChars)
        {
            throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}.macroChoice: longer than {BundleLimits.MaxMacroChoiceChars} characters.");
        }

        if (action.Channel is < ControllerAction.NoChannel or > 1000)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.channel: must be -1 (device macro) or 0..1000.");
        }

        action.Output = EnumName<ChannelOutputType>(action.Output, $"{path}.output");
        action.Button = EnumName<ControllerButtonType>(action.Button, $"{path}.button");
        action.Axis = EnumName<ControllerAxisType>(action.Axis, $"{path}.axis");
        action.Characteristic = EnumName<ControllerAxisCharacteristic>(action.Characteristic, $"{path}.characteristic");
        foreach (var (name, value) in new[]
        {
            ("maxOutputPercent", action.MaxOutputPercent), ("activeZonePercent", action.ActiveZonePercent), ("deadZonePercent", action.DeadZonePercent),
            ("maxServoAngle", action.MaxServoAngle), ("servoBaseAngle", action.ServoBaseAngle), ("stepperAngle", action.StepperAngle),
        })
        {
            if (value is < -3600 or > 3600)
            {
                throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}.{name}: {value} is out of range.");
            }
        }
    }

    private static void ValidateSequence(BundleSequence sequence, string path)
    {
        sequence.Name = NameResolver.Clean(sequence.Name, $"{path}.name");
        if (sequence.Points.Count > BundleLimits.MaxPoints)
        {
            throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}.controlPoints: {sequence.Points.Count} points, the limit is {BundleLimits.MaxPoints}.");
        }

        ValidatePoints(sequence.Points, $"{path}.controlPoints");
    }

    /// <summary>
    /// Checks control points: finite value -1..1, duration 1..60000 ms, total at most 600000 ms.
    /// </summary>
    /// <param name="points">The points.</param>
    /// <param name="path">JSON path or argument name for the error text.</param>
    public static void ValidatePoints(IReadOnlyList<BundlePoint> points, string path)
    {
        long total = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (!double.IsFinite(point.Value) || point.Value is < -1 or > 1)
            {
                throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}[{i}].value: must be a number between -1 and 1.");
            }

            if (point.DurationMs is < 1 or > BundleLimits.MaxPointDurationMs)
            {
                throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}[{i}].durationMs: must be 1..{BundleLimits.MaxPointDurationMs}.");
            }

            total += point.DurationMs;
        }

        if (total > BundleLimits.MaxTotalDurationMs)
        {
            throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}: the total duration {total} ms is beyond {BundleLimits.MaxTotalDurationMs} ms.");
        }
    }

    private static string EnumName<T>(string name, string path) where T : struct, Enum
        => EnumNames.TryParse<T>(name, out var value)
            ? value.ToString()
            : throw ControlErrors.Make(ControlErrors.InvalidBundle, $"{path}: '{name}' is not one of {EnumNames.List<T>()}.");

    private static void Text(string value, string path, int max)
    {
        if (value.Length > max)
        {
            throw ControlErrors.Make(ControlErrors.LimitExceeded, $"{path}: longer than {max} characters.");
        }
    }

    private static void RequireDistinct(IEnumerable<string> names, string what)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Where(n => !seen.Add(n)))
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, $"Two {what}s are named '{name}' (names are compared case-insensitively).");
        }
    }
}
