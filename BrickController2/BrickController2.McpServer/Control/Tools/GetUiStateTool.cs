// Tool get_ui_state: lists the open pages of the app (read-only).
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Reports the page stack (top first) with the known context of each page. It changes nothing and needs no "allow
/// control": it shows no more than the screen shows, and a client needs it before it asks for control.
/// </summary>
public sealed class GetUiStateTool : IMcpTool
{
    private readonly IUiNavigator _navigator;
    private readonly ControlSession _session;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public GetUiStateTool(IUiNavigator navigator, ControlSession session, TimeProvider time)
    {
        _navigator = navigator;
        _session = session;
        _time = time;
    }

    /// <inheritdoc />
    public string Name => "get_ui_state";

    /// <inheritdoc />
    public string Description =>
        "Lists the pages that are open in the app, top page first (page name, view model, modal flag and context such as deviceId, channel, creation, profile), "
        + "whether the app is on its start page (isHome), and which devices the pages use (devicesInUse, null when unknown). Read-only. Use it before navigate.";

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => ControlSchema.Object([]);

    /// <inheritdoc />
    public async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        ControlArgs.From(arguments);
        IReadOnlyList<UiPage> pages;
        try
        {
            pages = await UiStateJson.OnUiThreadAsync(_session, () => Task.FromResult(_navigator.GetPages()), cancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpToolException))
        {
            // No window page yet (app starting or closing).
            throw ControlErrors.Make(ControlErrors.UiUnavailable, $"The page stack cannot be read: {ex.Message}");
        }

        return new JsonObject
        {
            ["pages"] = UiStateJson.Pages(pages),
            ["depth"] = pages.Count,
            ["isHome"] = pages.Count <= 1,
            ["topPage"] = pages.Count > 0 ? pages[0].Page : null,
            ["devicesInUse"] = await UiStateJson.DevicesInUseAsync(_session, _time, cancellationToken),
        };
    }
}
