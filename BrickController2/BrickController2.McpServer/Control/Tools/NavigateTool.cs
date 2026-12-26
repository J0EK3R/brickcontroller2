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

    // After open: a device counts as connected only after it stayed Connected this long without a state change (a hub that is
    // still Connected from the page below may be disconnected right after the open).
    private static readonly TimeSpan StableWindow = TimeSpan.FromSeconds(2);

    // After open: how often the page stack is re-read to notice that the opened page closed itself.
    private static readonly TimeSpan StackCheckInterval = TimeSpan.FromMilliseconds(250);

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
        + "MCP is refused with device_owned_by_mcp (disconnect_device first). 'open' of a page that connects a hub (device, channel_setup, player) waits until the hub is "
        + "connected for 2 s without interruption, or until the opened page closed itself, up to timeoutMs (default 15000). Any navigate call is refused with navigation_busy while a device of an open page is still connecting or "
        + "disconnecting: wait a moment and retry (changing pages then can leave a reconnect loop of a closed page behind). After home / back the tool watches the devices of "
        + "the closed pages for watchMs; a device the app (re)connects although no open page uses it is listed in orphanedDevices, and only an app restart stops that. "
        + "The answer lists closedPages / openedPage, devicesStillBusy, orphanedDevices and the pages after the change; phasesMs shows where the time went (readMs, closeMs / openMs, settleMs, watchMs, probeMs) and elapsedMs is the total on the server.";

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
            ("timeoutMs", ControlSchema.Integer("Longest wait for the devices of closed pages to disconnect (home / back), or for the devices of the opened page to connect (open).", 1000, 30000, NavigateArgs.DefaultTimeoutMs)),
            ("watchMs", ControlSchema.Integer("Only home / back: how long the devices of the closed pages are watched for a reconnect by a leftover page loop (0 = no watch); limited by timeoutMs.", 0, 10000, NavigateArgs.DefaultWatchMs)));
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var request = NavigateArgs.Parse(arguments);
        var started = _time.GetTimestamp();
        var phases = new NavigatePhases(_time);
        var result = request.Action == NavigateAction.Open
            ? await OpenAsync(request, phases, cancellationToken)
            : await CloseAsync(request, phases, cancellationToken);
        result["devicesInUse"] = await phases.TimeAsync("probeMs", () => UiStateJson.DevicesInUseAsync(Session, _time, cancellationToken));
        var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
        result["elapsedMs"] = elapsed;
        result["phasesMs"] = phases.ToJson();
        _audit.Info($"navigate {request.Action.ToString().ToLowerInvariant()} took {elapsed} ms ({phases})");
        return result;
    }

    // home / back: read the stack, close, wait until the devices of the closed pages settled.
    private async Task<JsonObject> CloseAsync(NavigateRequest request, NavigatePhases phases, CancellationToken token)
    {
        var action = request.Action == NavigateAction.Home ? "home" : "back";
        var before = await phases.TimeAsync("readMs", () => ReadPagesAsync(token));
        RequireNotBusy(before);
        if (before.Count <= 1)
        {
            _audit.Info($"navigate {action}: already on the start page");
            return Describe(action, [], null, before, [], [], alreadyHome: true);
        }

        var started = _time.GetTimestamp();

        var closed = new List<UiPage>();
        IReadOnlyList<UiPage> after;
        try
        {
            after = await phases.TimeAsync("closeMs", () => UiStateJson.OnUiThreadAsync(
                Session,
                async () =>
                {
                    await (request.Action == NavigateAction.Home ? _navigator.CloseToRootAsync(closed) : _navigator.CloseTopAsync(closed));
                    return _navigator.GetPages();
                },
                token));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpToolException))
        {
            _audit.Warning($"navigate {action} failed after closing [{Names(closed)}]: {ex.GetType().Name}: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.NavigationFailed, $"{ex.Message} Pages closed before the failure: [{Names(closed)}].");
        }

        _audit.Info($"navigate {action}: closed [{Names(closed)}]");
        var busy = await phases.TimeAsync("settleMs", () => SettleAsync(closed, after, request.TimeoutMs, token));

        // The watch shares the timeoutMs budget with the settle wait, so the whole call stays bounded.
        var window = TimeSpan.FromMilliseconds(Math.Min(request.WatchMs, Math.Max(0, request.TimeoutMs - _time.GetElapsedTime(started).TotalMilliseconds)));
        var orphaned = await phases.TimeAsync("watchMs", () => WatchAsync(closed, after, window, token));
        if (orphaned.Count > 0)
        {
            _audit.Warning($"navigate {action}: orphaned device connection(s) [{string.Join(", ", orphaned)}] reconnected by the app without an open page; restart the app");
        }

        return Describe(action, closed, null, after, busy, orphaned, alreadyHome: false);
    }

    // open: resolve every id and check ownership first, then one dispatch that opens the page and reads the stack.
    private async Task<JsonObject> OpenAsync(NavigateRequest request, NavigatePhases phases, CancellationToken token)
    {
        var open = Resolve(request);
        RequireNotBusy(await phases.TimeAsync("readMs", () => ReadPagesAsync(token)));
        IReadOnlyList<UiPage> after;
        try
        {
            after = await phases.TimeAsync("openMs", () => UiStateJson.OnUiThreadAsync(
                Session,
                async () =>
                {
                    await _navigator.OpenAsync(open);
                    return _navigator.GetPages();
                },
                token));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpToolException))
        {
            _audit.Warning($"navigate open {request.Page} failed: {ex.GetType().Name}: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.NavigationFailed, $"The page '{request.Page}' could not be opened: {ex.Message}");
        }

        _audit.Info($"navigate open {request.Page} {Arguments(request)}");
        var busy = await phases.TimeAsync("settleMs", () => SettleOpenedAsync(open, after.Count, request.TimeoutMs, token));
        return Describe("open", [], after.FirstOrDefault(), after, busy, [], alreadyHome: false);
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
                var involved = SnapshotDevices().Where(d => creation.GetDeviceIds().Contains(d.Id, StringComparer.OrdinalIgnoreCase)).ToList();
                RequireNotOwned(involved);
                return new OpenPageRequest(OpenPageKind.Player, Creation: creation, Profile: profile);
            }
        }
    }

    // Snapshot of the creation list (it changes on the UI thread while tools run on another).
    private Creation FindCreation(string key) => NavigateArgs.ResolveCreation(_creations.Creations.ToArray(), key);

    // Snapshot of the device list.
    private IReadOnlyList<Device> SnapshotDevices() => BrickController2.McpServer.Tools.ToolJson.Snapshot(Devices.Devices);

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
        var ids = ClosedOnlyDevices(closed, remaining);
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

    // Refuses to navigate while a device of an open page is mid-transition. Closing a page during a connect, or opening one
    // during a disconnect, is what leaves a dead page view model whose connect loop keeps reconnecting the hub.
    private void RequireNotBusy(IReadOnlyList<UiPage> pages)
    {
        var ids = pages.SelectMany(PageDevices).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var transitioning = SnapshotDevices()
            .Where(d => ids.Contains(d.Id, StringComparer.OrdinalIgnoreCase))
            .Where(d => d.DeviceState is DeviceState.Connecting or DeviceState.Disconnecting && Session.GetOwned(d) is null)
            .Select(d => $"{d.Id} ({d.DeviceState})")
            .ToList();
        if (transitioning.Count > 0)
        {
            throw ControlErrors.Make(ControlErrors.NavigationBusy, $"A device of an open page is still changing its connection: {string.Join(", ", transitioning)}. Wait until it is connected or disconnected (get_ui_state / list_devices), then retry.");
        }
    }

    // Devices named by the closed pages that no remaining page names.
    private static List<string> ClosedOnlyDevices(IReadOnlyList<UiPage> closed, IReadOnlyList<UiPage> remaining)
    {
        var still = remaining.SelectMany(PageDevices).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return closed.SelectMany(PageDevices).Where(id => !still.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // The devices a freshly opened page connects by itself (only the device, channel setup and player pages do).
    private static List<string> ConnectingDevices(OpenPageRequest open) => open.Kind switch
    {
        OpenPageKind.Device or OpenPageKind.ChannelSetup => open.Device is null ? [] : [open.Device.Id],
        OpenPageKind.Player => open.Creation?.GetDeviceIds().Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [],
        _ => [],
    };

    // After open: waits (bounded by timeoutMs) until every device the page connects has been continuously Connected for StableWindow, or the opened page left the
    // page stack (it closed itself: failed or cancelled). There is deliberately no "connect never started" shortcut and no
    // "Disconnected after Connecting means failed" shortcut: the page starts connecting late (up to a few seconds after
    // the push) and a hub may go Connecting -> Disconnected -> Connecting during its internal retry. Returns the ids that were
    // not stably Connected at the end. The window is measured from the open or from the last observed state change of the device.
    private async Task<IReadOnlyList<string>> SettleOpenedAsync(OpenPageRequest open, int pageCount, int timeoutMs, CancellationToken token)
    {
        var ids = ConnectingDevices(open);
        var started = _time.GetTimestamp();
        var lastStackCheck = started;
        var lastChange = new Dictionary<string, (DeviceState State, long At)>(StringComparer.OrdinalIgnoreCase);
        while (ids.Count > 0)
        {
            var pending = new List<string>();
            foreach (var device in SnapshotDevices().Where(d => ids.Contains(d.Id, StringComparer.OrdinalIgnoreCase)))
            {
                // Remember when the state was first seen or last changed.
                if (!lastChange.TryGetValue(device.Id, out var seen) || seen.State != device.DeviceState)
                {
                    seen = (device.DeviceState, _time.GetTimestamp());
                    lastChange[device.Id] = seen;
                }

                if (device.DeviceState != DeviceState.Connected || _time.GetElapsedTime(seen.At) < StableWindow)
                {
                    pending.Add(device.Id);
                }
            }

            if (pending.Count == 0)
            {
                return [];
            }

            if (_time.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(timeoutMs))
            {
                return pending;
            }

            if (_time.GetElapsedTime(lastStackCheck) >= StackCheckInterval)
            {
                lastStackCheck = _time.GetTimestamp();
                if (await PageClosedAsync(pageCount, token))
                {
                    return pending;
                }
            }

            await Task.Delay(PollInterval, _time, token);
        }

        return [];
    }

    // Whether the stack got smaller than right after the open (the opened page, or one above it, closed itself).
    // An unreadable stack counts as "not closed": the timeout still ends the wait.
    private async Task<bool> PageClosedAsync(int pageCount, CancellationToken token)
    {
        try
        {
            return (await ReadPagesAsync(token)).Count < pageCount;
        }
        catch (McpToolException)
        {
            return false;
        }
    }

    // After home / back: watches the devices of the closed pages for the window. A device that the app (re)connects in that time
    // while no page uses it can only be the connect loop of a dead page view model. Devices of a remaining page, devices in use by
    // the UI probe at the end and MCP-owned devices are not orphaned.
    private async Task<IReadOnlyList<string>> WatchAsync(IReadOnlyList<UiPage> closed, IReadOnlyList<UiPage> remaining, TimeSpan window, CancellationToken token)
    {
        // Only devices the app really knows can be reconnected; without any the watch would only burn time.
        var known = SnapshotDevices().Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = ClosedOnlyDevices(closed, remaining).Where(known.Contains).ToList();
        if (ids.Count == 0 || window <= TimeSpan.Zero)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var started = _time.GetTimestamp();
        while (true)
        {
            seen.UnionWith(SnapshotDevices()
                .Where(d => ids.Contains(d.Id, StringComparer.OrdinalIgnoreCase))
                .Where(d => d.DeviceState is DeviceState.Connecting or DeviceState.Connected && Session.GetOwned(d) is null)
                .Select(d => d.Id));
            if (_time.GetElapsedTime(started) >= window)
            {
                break;
            }

            await Task.Delay(PollInterval, _time, token);
        }

        // A null probe answer means unknown: then only the remaining pages (already excluded above) count.
        var inUse = (await UiStateJson.DevicesInUseAsync(Session, _time, token))?.Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return seen.Where(id => inUse is null || !inUse.Contains(id)).Order(StringComparer.Ordinal).ToList();
    }

    // Devices that are mid-transition, or connected by the app although their page is gone.
    private List<Device> BusyDevices(IEnumerable<string> ids) => SnapshotDevices()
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

    private static JsonObject Describe(string action, IReadOnlyList<UiPage> closed, UiPage? opened, IReadOnlyList<UiPage> pages, IReadOnlyList<string> busy, IReadOnlyList<string> orphaned, bool alreadyHome)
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
        if (action != "open")
        {
            json["orphanedDevices"] = new JsonArray(orphaned.Select(id => (JsonNode)id).ToArray());
        }

        if (orphaned.Count > 0)
        {
            json["orphanedHint"] = "The app reconnected these devices although no open page uses them (a closed page kept its connect loop running). Disconnecting does not help; restart the app.";
        }

        json["pages"] = UiStateJson.Pages(pages);
        return json;
    }
}
