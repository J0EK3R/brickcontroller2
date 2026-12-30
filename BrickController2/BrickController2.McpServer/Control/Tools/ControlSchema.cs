// Schema builders the stage 1 Schema class does not offer (numbers, booleans, arrays).
using System.Linq;
using System.Text.Json.Nodes;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Helpers to build the <c>inputSchema</c> of the control tools. The stage 1 <c>Schema</c> class is not edited.
/// </summary>
public static class ControlSchema
{
    /// <summary>
    /// A number property.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    /// <param name="minimum">Smallest value.</param>
    /// <param name="maximum">Largest value.</param>
    public static JsonObject Number(string description, double minimum, double maximum)
        => new() { ["type"] = "number", ["description"] = description, ["minimum"] = minimum, ["maximum"] = maximum };

    /// <summary>
    /// A boolean property.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    /// <param name="defaultValue">Documented default.</param>
    public static JsonObject Boolean(string description, bool defaultValue)
        => new() { ["type"] = "boolean", ["description"] = description, ["default"] = defaultValue };

    /// <summary>
    /// An integer property with limits and a documented default.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    /// <param name="minimum">Smallest value.</param>
    /// <param name="maximum">Largest value.</param>
    /// <param name="defaultValue">Documented default.</param>
    public static JsonObject Integer(string description, long minimum, long maximum, long? defaultValue = null)
    {
        var schema = new JsonObject { ["type"] = "integer", ["description"] = description, ["minimum"] = minimum, ["maximum"] = maximum };
        if (defaultValue is not null)
        {
            schema["default"] = defaultValue;
        }

        return schema;
    }

    /// <summary>
    /// An array property.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    /// <param name="items">Schema of one item.</param>
    /// <param name="minItems">Smallest number of items.</param>
    /// <param name="maxItems">Largest number of items.</param>
    public static JsonObject Array(string description, JsonObject items, int minItems, int maxItems)
        => new() { ["type"] = "array", ["description"] = description, ["minItems"] = minItems, ["maxItems"] = maxItems, ["items"] = items };

    /// <summary>
    /// An object schema with required list and properties (additionalProperties false).
    /// </summary>
    /// <param name="required">Required property names.</param>
    /// <param name="properties">The properties.</param>
    public static JsonObject Object(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var props = new JsonObject();
        foreach (var (name, schema) in properties)
        {
            props[name] = schema;
        }

        var result = new JsonObject { ["type"] = "object", ["properties"] = props, ["additionalProperties"] = false };
        if (required.Length > 0)
        {
            result["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
        }

        return result;
    }

    /// <summary>
    /// A string property with an optional length limit.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    /// <param name="maxLength">Largest length, or null.</param>
    public static JsonObject Text(string description, int? maxLength = null)
    {
        var schema = new JsonObject { ["type"] = "string", ["description"] = description };
        if (maxLength is not null)
        {
            schema["maxLength"] = maxLength;
        }

        return schema;
    }
}
