// UsbStickTool: one MCP tool of the USB advertiser stick, defined by a name, a schema and a handler.
using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;

namespace BrickController2.Linux.Ext.UsbStick;

/// <summary>
/// A tool whose behaviour is a delegate: the ten stick tools share name / description / schema plumbing and the translation of
/// <see cref="StickToolException"/> into a tool error, which is all this class does.
/// </summary>
public sealed class UsbStickTool : IMcpTool
{
    private readonly string[] _known;
    private readonly JsonObject _schema;
    private readonly Func<ControlArgs, CancellationToken, Task<JsonObject>> _run;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="name">Tool name (prefix usb_stick_).</param>
    /// <param name="description">Description shown to the client.</param>
    /// <param name="readOnly">True when the tool never changes anything.</param>
    /// <param name="schema">Input schema.</param>
    /// <param name="known">All argument names the schema declares (unknown ones are rejected).</param>
    /// <param name="run">The implementation.</param>
    public UsbStickTool(string name, string description, bool readOnly, JsonObject schema, string[] known, Func<ControlArgs, CancellationToken, Task<JsonObject>> run)
    {
        Name = name;
        Description = description;
        IsReadOnly = readOnly;
        _schema = schema;
        _known = known;
        _run = run;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public bool IsReadOnly { get; }

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => (JsonObject)_schema.DeepClone();

    /// <inheritdoc />
    public async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var args = ControlArgs.From(arguments, _known);
        try
        {
            return await _run(args, cancellationToken).ConfigureAwait(false);
        }
        catch (StickToolException ex)
        {
            // the code stays machine readable at the start of the text, like the other control errors
            throw ControlErrors.Make(ex.Code, ex.Message);
        }
    }
}
