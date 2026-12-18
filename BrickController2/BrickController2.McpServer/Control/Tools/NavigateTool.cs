// Tool navigate: closes pages (home, back) or opens a whitelisted page.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Steers the page navigation of the app. <c>home</c> and <c>back</c> close pages one by one, so every page runs its own
/// cleanup (a channel setup page disconnects its hub); the hub stays powered, the app and the MCP server keep running.
/// <c>open</c> shows one of a fixed list of pages through the app's own navigation service. The tool never operates
/// controls inside a page. Arguments are validated and ids resolved before the UI thread is touched.
/// </summary>
public sealed class NavigateTool : ControlToolBase
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    // A device that is still plainly "Connected" after the pages closed gets this long to start disconnecting.
    private static readonly TimeSpan ConnectedGrace = TimeSpan.FromSeconds(1);

    private readonly IUiNavigator _navigator;
    private readonly ICreationManager _creations;
    private readonly ControlAudit _audit;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public NavigateTool(ControlGate gate, IDeviceManager devices, ControlSession session, IUiNavigator navigator, ICreationManager creations, ControlAudit audit, TimeProvider time)
        : base(gate, devices, session)
    {
        _navigator = navigator;
        _creations = creations;
        _audit = audit;
        _time = time;
    }

    /// <inheritdoc />
    public override string Name => "navigate";

    /// <inheritdoc />
    public override string Description =>
        "Steers the app's page navigation (needs 'allow control'). action 'home': closes all pages down to the start page, page by page, so every page releases its devices "
        + "(for example the channel setup page disconnects the hub; the hub stays powered); connect_device works afterwards. action 'back': closes the top page. action 'open': "
        + "shows one page: settings, devices, device (deviceId), device_settings (deviceId), channel_setup (deviceId, channel; opens as channel test and connects the hub), "
        + "creation (creation id or name), player (creation, optional profile id or name; skips the creation page's own pre-checks for missing sequences or macros). "
        + "Pages are closed WITHOUT saving: unsaved editor changes are lost. Controls inside a page cannot be operated. Opening a page that would connect a device owned by "
        + "MCP is refused with device_owned_by_mcp (disconnect_device first). The answer lists closedPages / openedPage, devicesStillBusy and the pages after the change.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema()
    {
        var action = ControlSchema.Text("home = close all pages down to the start page; back = close the top page; open = show the page given in 'page'.");
        action["enum"] = new JsonArray("home", "back", "open");
        var page = ControlSchema.Text("Only with action open: the page to show.");
        page["enum"] = new JsonArray(NavigateArgs.PageNames.Select(n => (JsonNode)n).ToArray());
        var creation = new JsonObject
        {
            ["type"] = new JsonArray("string", "integer"),
            ["description"] = "Creation id (number) or name (case-insensitive), for the pages creation and player.",
        };
        var profile = new JsonObject
        {
            ["type"] = new JsonArray("string", "integer"),
            ["description"] = "Only for page player: controller profile id or name (default: the first profile).",
        };
        return ControlSchema.Object(
            ["action"],
            ("action", action),
            ("page", page),
            ("deviceId", ControlSchema.Text("Device id from list_devices, for the pages device, device_settings and channel_setup.")),
            ("channel", ControlSchema.Integer("Channel number (0-based), for page channel_setup.", 0, 255)),
            ("creation", creation),
            ("profile", profile),
            ("timeoutMs", ControlSchema.Integer("Longest wait for the devices of closed pages to disconnect.", 1000, 10000, NavigateArgs.DefaultTimeoutMs)));
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var request = NavigateArgs.Parse(arguments);
        var started = _time.GetTimestamp();
        var result = request.Action == NavigateAction.Open
            ? await OpenAsync(request, cancellationToken)
            : await CloseAsync(request, cancellationToken);
        result["devicesInUse"] = await UiStateJson.DevicesInUseAsync(Session, _time, cancellationToken);
        result["elapsedMs"] = (long)_time.GetElapsedTime(started).TotalMilliseconds;
        return result;
    }

    // home / back: read the stack, close, wait until the devices of the closed pages settled.
    private async Task<JsonObject> CloseAsync(NavigateRequest request, CancellationToken token)
    {
        var action = request.Action == NavigateAction.Home ? "home" : "back";
        var before = await ReadPagesAsync(token);
        if (before.Count <= 1)
        {
            _audit.Info($"navigate {action}: already on the start page");
            return Describe(action, [], null, before, [], alreadyHome: true);
        }

        var closed = new List<UiPage>();
        IReadOnlyList<UiPage> after;
        try
        {
            after = await UiStateJson.OnUiThreadAsync(
                Session,
                async () =>
                {
                    await (request.Action == NavigateAction.Home ? _navigator.CloseToRootAsync(closed) : _navigator.CloseTopAsync(closed));
                    return _navigator.GetPages();
                },
                token);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpToolException))
        {
            _audit.Warning($"navigate {action} failed after closing [{Names(closed)}]: {ex.GetType().Name}: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.NavigationFailed, $"{ex.Message} Pages closed before the failure: [{Names(closed)}].");
        }

        _audit.Info($"navigate {action}: closed [{Names(closed)}]");
        var busy = await SettleAsync(closed, after, request.TimeoutMs, token);
        return Describe(action, closed, null, after, busy, alreadyHome: false);
    }

    // open: resolve every id and check ownership first, then one dispatch that opens the page and reads the stack.
    private async Task<JsonObject> OpenAsync(NavigateRequest request, CancellationToken token)
    {
        var open = Resolve(request);
        IReadOnlyList<UiPage> after;
        try
        {
            after = await UiStateJson.OnUiThreadAsync(
                Session,
                async () =>
                {
                    await _navigator.OpenAsync(open);
                    return _navigator.GetPages();
                },
                token);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpToolException))
        {
            _audit.Warning($"navigate open {request.Page} failed: {ex.GetType().Name}: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.NavigationFailed, $"The page '{request.Page}' could not be opened: {ex.Message}");
        }

        _audit.Info($"navigate open {request.Page} {Arguments(request)}");
        return Describe("open", [], after.FirstOrDefault(), after, [], alreadyHome: false);
    }

    // Looks up devices, creations and profiles and refuses pages that would connect a device MCP owns.
    private OpenPageRequest Resolve(NavigateRequest request)
    {
        switch (request.Page!.Value)
        {
            case OpenPageKind.Settings:
            case OpenPageKind.Devices:
                return new OpenPageRequest(request.Page.Value);
            case OpenPageKind.Device:
            {
                var device = FindDevice(request.DeviceId!);
                RequireNotOwned([device]);
                return new OpenPageRequest(OpenPageKind.Device, device);
            }

            case OpenPageKind.DeviceSettings:
                return new OpenPageRequest(OpenPageKind.DeviceSettings, FindDevice(request.DeviceId!));
            case OpenPageKind.ChannelSetup:
            {
                var device = FindDevice(request.DeviceId!);
                if (request.Channel!.Value >= device.NumberOfChannels)
                {
                    throw new McpArgumentException($"Channel {request.Channel} does not exist (the device has {device.NumberOfChannels} channels).");
                }

                RequireNotOwned([device]);
                return new OpenPageRequest(OpenPageKind.ChannelSetup, device, NavigateArgs.CreateChannelTestAction(device, request.Channel.Value));
            }

            case OpenPageKind.Creation:
                return new OpenPageRequest(OpenPageKind.Creation, Creation: FindCreation(request.Creation!));
            default:
            {
                var creation = FindCreation(request.Creation!);
                var profile = NavigateArgs.ResolveProfile(creation, request.Profile);
                var involved = ToolJsonDevices().Where(d => creation.GetDeviceIds().Contains(d.Id, StringComparer.OrdinalIgnoreCase)).ToList();
                RequireNotOwned(involved);
                return new OpenPageRequest(OpenPageKind.Player, Creation: creation, Profile: profile);
            }
        }
    }

    // Snapshot of the creation list (it changes on the UI thread while tools run on another).
    private Creation FindCreation(string key) => NavigateArgs.ResolveCreation(_creations.Creations.ToArray(), key);

    // Snapshot of the device list.
    private IReadOnlyList<Device> ToolJsonDevices() => BrickController2.McpServer.Tools.ToolJson.Snapshot(Devices.Devices);

    // Pages that connect their device themselves must not fight an MCP connection (the reverse is connect_device's device_in_use).
    private void RequireNotOwned(IEnumerable<Device> devices)
    {
        foreach (var device in devices.Where(d => Session.GetOwned(d) is not null))
        {
            throw ControlErrors.Make(ControlErrors.DeviceOwnedByMcp, $"Device '{device.Id}' is connected by MCP; use disconnect_device first, because the page would connect it itself.");
        }
    }

    // Reads the page stack on the UI thread.
    private async Task<IReadOnlyList<UiPage>> ReadPagesAsync(CancellationToken token)
    {
        try
        {
            return await UiStateJson.OnUiThreadAsync(Session, () => Task.FromResult(_navigator.GetPages()), token);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpToolException))
        {
            throw ControlErrors.Make(ControlErrors.UiUnavailable, $"The page stack cannot be read: {ex.Message}");
        }
    }

    // Waits (bounded) until the devices of the closed pages are no longer connecting, disconnecting or left connected
    // (the page cleanup is an async void that finishes after the pop). Returns the ids that are still busy.
    private async Task<IReadOnlyList<string>> SettleAsync(IReadOnlyList<UiPage> closed, IReadOnlyList<UiPage> remaining, int timeoutMs, CancellationToken token)
    {
        var still = remaining.SelectMany(PageDevices).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = closed.SelectMany(PageDevices).Where(id => !still.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var started = _time.GetTimestamp();
        while (ids.Count > 0)
        {
            var busy = BusyDevices(ids);
            var elapsed = _time.GetElapsedTime(started);
            var onlyConnected = busy.All(d => d.DeviceState == DeviceState.Connected);
            if (busy.Count == 0)
            {
                return [];
            }

            if (elapsed >= TimeSpan.FromMilliseconds(timeoutMs) || (onlyConnected && elapsed >= ConnectedGrace))
            {
                return busy.Select(d => d.Id).ToList();
            }

            await Task.Delay(PollInterval, _time, token);
        }

        return [];
    }

    // Devices that are mid-transition, or connected by the app although their page is gone.
    private List<Device> BusyDevices(IEnumerable<string> ids) => ToolJsonDevices()
        .Where(d => ids.Contains(d.Id, StringComparer.OrdinalIgnoreCase))
        .Where(d => d.DeviceState is DeviceState.Connecting or DeviceState.Disconnecting
            || (d.DeviceState == DeviceState.Connected && Session.GetOwned(d) is null))
        .ToList();

    // Every device id a page names.
    private static IEnumerable<string> PageDevices(UiPage page)
        => (page.DeviceIds ?? []).Concat(page.DeviceId is null ? [] : [page.DeviceId]);

    private static string Names(IEnumerable<UiPage> pages) => string.Join(", ", pages.Select(p => p.Page));

    private static string Arguments(NavigateRequest r)
        => string.Join(' ', new[] { r.DeviceId is null ? null : $"deviceId={r.DeviceId}", r.Channel is null ? null : $"channel={r.Channel}", r.Creation is null ? null : $"creation={r.Creation}", r.Profile is null ? null : $"profile={r.Profile}" }.Where(s => s is not null));

    private static JsonObject Describe(string action, IReadOnlyList<UiPage> closed, UiPage? opened, IReadOnlyList<UiPage> pages, IReadOnlyList<string> busy, bool alreadyHome)
    {
        var json = new JsonObject
        {
            ["action"] = action,
            ["alreadyHome"] = alreadyHome,
            ["closedPages"] = UiStateJson.Pages(closed),
        };
        if (opened is not null)
        {
            json["openedPage"] = UiStateJson.Page(opened);
        }

        json["devicesStillBusy"] = new JsonArray(busy.Select(id => (JsonNode)id).ToArray());
        json["pages"] = UiStateJson.Pages(pages);
        return json;
    }
}
