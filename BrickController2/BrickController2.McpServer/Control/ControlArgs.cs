// Typed access to the raw JSON arguments for the types ToolArguments does not offer (numbers, booleans, arrays).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control;

/// <summary>
/// <see cref="ToolArguments"/> only offers strings and integers. The control tools also need decimal numbers, booleans
/// and arrays, so they read the raw object (<c>ToolArguments.Raw</c>). All problems are <see cref="McpArgumentException"/>.
/// </summary>
public sealed class ControlArgs
{
    private readonly JsonObject _json;

    private ControlArgs(JsonObject json)
    {
        _json = json;
    }

    /// <summary>
    /// Wraps the arguments of a call and rejects unknown property names.
    /// </summary>
    /// <param name="arguments">The call arguments.</param>
    /// <param name="known">All property names the tool accepts.</param>
    public static ControlArgs From(ToolArguments arguments, params string[] known)
    {
        var json = arguments.Raw;
        foreach (var property in json)
        {
            if (!known.Contains(property.Key, StringComparer.Ordinal))
            {
                throw new McpArgumentException($"Unknown argument '{property.Key}'.");
            }
        }

        return new ControlArgs(json);
    }

    /// <summary>
    /// Whether the argument is present (and not null).
    /// </summary>
    /// <param name="name">Argument name.</param>
    public bool Has(string name) => _json[name] is not null;

    /// <summary>
    /// Optional string argument.
    /// </summary>
    /// <param name="name">Argument name.</param>
    public string? GetString(string name)
    {
        var node = _json[name];
        return node is null ? null
            : node is JsonValue v && v.TryGetValue<string>(out var s) ? s
            : throw new McpArgumentException($"Argument '{name}' must be a string.");
    }

    /// <summary>
    /// Required non-empty string argument.
    /// </summary>
    /// <param name="name">Argument name.</param>
    public string GetRequiredString(string name)
        => GetString(name) is { Length: > 0 } s ? s : throw new McpArgumentException($"Argument '{name}' is required.");

    /// <summary>
    /// Optional identifier given either as a string (a name) or as an integer (an id); an integer is returned as its text.
    /// </summary>
    /// <param name="name">Argument name.</param>
    public string? GetIdOrName(string name)
    {
        var node = _json[name];
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            return s;
        }

        return node is JsonValue n && TryGetDouble(n, out var d) && d == Math.Floor(d) && Math.Abs(d) < int.MaxValue
            ? ((int)d).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : throw new McpArgumentException($"Argument '{name}' must be a string or an integer.");
    }

    /// <summary>
    /// Optional object argument (returned as it is, the caller validates the content).
    /// </summary>
    /// <param name="name">Argument name.</param>
    public JsonObject? GetObject(string name)
    {
        var node = _json[name];
        return node is null ? null : node as JsonObject ?? throw new McpArgumentException($"Argument '{name}' must be an object.");
    }

    /// <summary>
    /// Optional object whose values are all strings (for example a device id mapping).
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="maxItems">Largest allowed number of entries.</param>
    public Dictionary<string, string> GetStringMap(string name, int maxItems)
    {
        var map = new Dictionary<string, string>();
        var node = GetObject(name);
        if (node is null)
        {
            return map;
        }

        if (node.Count > maxItems)
        {
            throw new McpArgumentException($"Argument '{name}' has more than {maxItems} entries.");
        }

        foreach (var (key, value) in node)
        {
            map[key] = value is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0
                ? text
                : throw new McpArgumentException($"The value of '{name}.{key}' must be a non-empty string.");
        }

        return map;
    }

    /// <summary>
    /// Optional boolean argument.
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="defaultValue">Value when absent.</param>
    public bool GetBool(string name, bool defaultValue)
    {
        var node = _json[name];
        return node is null ? defaultValue
            : node is JsonValue v && v.TryGetValue<bool>(out var b) ? b
            : throw new McpArgumentException($"Argument '{name}' must be a boolean.");
    }

    /// <summary>
    /// Optional integer argument with range.
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="defaultValue">Value when absent.</param>
    /// <param name="min">Smallest allowed value.</param>
    /// <param name="max">Largest allowed value.</param>
    public int GetInt(string name, int defaultValue, int min, int max)
    {
        var node = _json[name];
        if (node is null)
        {
            return defaultValue;
        }

        if (node is not JsonValue v || !TryGetDouble(v, out var d) || d != Math.Floor(d))
        {
            throw new McpArgumentException($"Argument '{name}' must be an integer.");
        }

        return d < min || d > max ? throw new McpArgumentException($"Argument '{name}' must be between {min} and {max}.") : (int)d;
    }

    /// <summary>
    /// Required finite number with range (no clamping).
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="min">Smallest allowed value.</param>
    /// <param name="max">Largest allowed value.</param>
    public float GetRequiredNumber(string name, double min, double max)
    {
        var node = _json[name] ?? throw new McpArgumentException($"Argument '{name}' is required.");
        if (node is not JsonValue v || !TryGetDouble(v, out var d) || !double.IsFinite(d))
        {
            throw new McpArgumentException($"Argument '{name}' must be a number.");
        }

        return d < min || d > max ? throw new McpArgumentException($"Argument '{name}' must be between {min} and {max}.") : (float)d;
    }

    /// <summary>
    /// Optional array of objects.
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="maxItems">Largest allowed number of items.</param>
    /// <returns>The items as argument wrappers (null when absent).</returns>
    public ControlArgs[]? GetObjectArray(string name, int maxItems, params string[] itemProperties)
    {
        var node = _json[name];
        if (node is null)
        {
            return null;
        }

        if (node is not JsonArray array)
        {
            throw new McpArgumentException($"Argument '{name}' must be an array.");
        }

        if (array.Count > maxItems)
        {
            throw new McpArgumentException($"Argument '{name}' has more than {maxItems} items.");
        }

        return array.Select(item => item is JsonObject o
            ? Validated(o, itemProperties)
            : throw new McpArgumentException($"Items of '{name}' must be objects.")).ToArray();
    }

    /// <summary>
    /// Optional array of strings.
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="maxItems">Largest allowed number of items.</param>
    /// <returns>The items (null when absent).</returns>
    public string[]? GetStringArray(string name, int maxItems)
    {
        var node = _json[name];
        if (node is null)
        {
            return null;
        }

        if (node is not JsonArray array)
        {
            throw new McpArgumentException($"Argument '{name}' must be an array.");
        }

        if (array.Count > maxItems)
        {
            throw new McpArgumentException($"Argument '{name}' has more than {maxItems} items.");
        }

        return array.Select(item => item is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : throw new McpArgumentException($"Items of '{name}' must be strings.")).ToArray();
    }

    private static ControlArgs Validated(JsonObject item, string[] known)
    {
        foreach (var property in item)
        {
            if (!known.Contains(property.Key, StringComparer.Ordinal))
            {
                throw new McpArgumentException($"Unknown item property '{property.Key}'.");
            }
        }

        return new ControlArgs(item);
    }

    // Accepts any JSON number (integer or decimal).
    private static bool TryGetDouble(JsonValue value, out double d)
    {
        if (value.TryGetValue(out d))
        {
            return true;
        }

        if (value.TryGetValue<long>(out var l))
        {
            d = l;
            return true;
        }

        d = 0;
        return false;
    }
}
