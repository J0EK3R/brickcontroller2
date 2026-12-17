// Typed, validating access to the arguments of a tools/call request.
using System;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrickController2.McpServer.Protocol;

/// <summary>
/// Wraps the argument object of a tool call and converts values with range checks.
/// Problems are reported as <see cref="McpArgumentException"/> (JSON-RPC -32602).
/// </summary>
public sealed class ToolArguments
{
    private readonly JsonObject _arguments;

    /// <summary>
    /// Creates the wrapper.
    /// </summary>
    /// <param name="arguments">The raw argument object.</param>
    public ToolArguments(JsonObject? arguments)
    {
        _arguments = arguments ?? new JsonObject();
    }

    /// <summary>
    /// The raw argument object for tools that need types the typed getters do not offer (numbers, booleans, arrays).
    /// </summary>
    internal JsonObject Raw => _arguments;

    /// <summary>
    /// Returns an optional string argument.
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <returns>The value or null when absent or null.</returns>
    public string? GetString(string name)
    {
        var node = _arguments[name];
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        throw new McpArgumentException($"Argument '{name}' must be a string.");
    }

    /// <summary>
    /// Returns a required, non-empty string argument.
    /// </summary>
    /// <param name="name">Argument name.</param>
    public string GetRequiredString(string name)
    {
        var text = GetString(name);
        return string.IsNullOrEmpty(text) ? throw new McpArgumentException($"Argument '{name}' is required.") : text;
    }

    /// <summary>
    /// Returns an optional integer argument with default and range.
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="defaultValue">Value used when the argument is absent.</param>
    /// <param name="min">Smallest allowed value.</param>
    /// <param name="max">Largest allowed value.</param>
    public long GetInt(string name, long defaultValue, long min = long.MinValue, long max = long.MaxValue)
    {
        var node = _arguments[name];
        if (node is null)
        {
            return defaultValue;
        }

        if (node is not JsonValue value || !TryGetLong(value, out var number))
        {
            throw new McpArgumentException($"Argument '{name}' must be an integer.");
        }

        return number < min || number > max
            ? throw new McpArgumentException($"Argument '{name}' must be between {min} and {max}.")
            : number;
    }

    /// <summary>
    /// Returns an optional string argument restricted to a set of allowed values (case-insensitive).
    /// </summary>
    /// <param name="name">Argument name.</param>
    /// <param name="defaultValue">Value used when the argument is absent.</param>
    /// <param name="allowed">The allowed lower case values.</param>
    /// <returns>The lower case value.</returns>
    public string GetChoice(string name, string defaultValue, params string[] allowed)
    {
        var text = GetString(name)?.ToLowerInvariant();
        if (text is null)
        {
            return defaultValue;
        }

        return Array.IndexOf(allowed, text) >= 0
            ? text
            : throw new McpArgumentException($"Argument '{name}' must be one of: {string.Join(", ", allowed)}.");
    }

    // Accepts JSON numbers without fraction (also 5.0) but not strings or fractions.
    private static bool TryGetLong(JsonValue value, out long number)
    {
        if (value.TryGetValue(out number))
        {
            return true;
        }

        if (value.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < 9e15)
        {
            number = (long)d;
            return true;
        }

        number = 0;
        return false;
    }
}
