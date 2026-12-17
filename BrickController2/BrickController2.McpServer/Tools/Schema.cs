// Tiny builders for the JSON schema of tool arguments.
using System.Linq;
using System.Text.Json.Nodes;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Helpers to build <c>inputSchema</c> objects.
/// </summary>
public static class Schema
{
    /// <summary>
    /// An object schema.
    /// </summary>
    /// <param name="required">Names of the required properties.</param>
    /// <param name="properties">The properties as (name, schema) pairs.</param>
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
    /// A string property.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    /// <param name="choices">Optional allowed values.</param>
    public static JsonObject String(string description, params string[] choices)
    {
        var schema = new JsonObject { ["type"] = "string", ["description"] = description };
        if (choices.Length > 0)
        {
            schema["enum"] = new JsonArray(choices.Select(c => (JsonNode)c).ToArray());
        }

        return schema;
    }

    /// <summary>
    /// An integer property.
    /// </summary>
    /// <param name="description">Description for the model.</param>
    /// <param name="minimum">Smallest value, if limited.</param>
    /// <param name="maximum">Largest value, if limited.</param>
    public static JsonObject Integer(string description, long? minimum = null, long? maximum = null)
    {
        var schema = new JsonObject { ["type"] = "integer", ["description"] = description };
        if (minimum is not null)
        {
            schema["minimum"] = minimum;
        }

        if (maximum is not null)
        {
            schema["maximum"] = maximum;
        }

        return schema;
    }
}
