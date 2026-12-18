// JSON and UI-thread helpers shared by get_ui_state and navigate.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Converts pages to JSON and runs navigator calls on the UI thread with the stable error code for an unreachable UI.
/// </summary>
public static class UiStateJson
{
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// One page as JSON; only the members that are set appear.
    /// </summary>
    /// <param name="page">The page.</param>
    public static JsonObject Page(UiPage page)
    {
        var json = new JsonObject
        {
            ["page"] = page.Page,
            ["viewModel"] = page.ViewModel,
            ["modal"] = page.Modal,
            ["index"] = page.Index,
        };
        Set(json, "deviceId", page.DeviceId);
        Set(json, "channel", page.Channel);
        Set(json, "creation", page.Creation);
        Set(json, "creationId", page.CreationId);
        Set(json, "profile", page.Profile);
        if (page.DeviceIds is { Count: > 0 })
        {
            json["deviceIds"] = new JsonArray(page.DeviceIds.Select(id => (JsonNode)id).ToArray());
        }

        return json;
    }

    /// <summary>
    /// A list of pages as a JSON array.
    /// </summary>
    /// <param name="pages">The pages.</param>
    public static JsonArray Pages(IEnumerable<UiPage> pages) => new(pages.Select(p => (JsonNode)Page(p)).ToArray());

    /// <summary>
    /// Runs the work on the UI thread. An unreachable UI (hand-over timeout, no window) is <c>ui_unavailable</c>;
    /// every other exception of the work is passed on unchanged.
    /// </summary>
    /// <typeparam name="T">Result type.</typeparam>
    /// <param name="session">Provides the dispatcher.</param>
    /// <param name="work">The work, runs on the UI thread.</param>
    /// <param name="token">Cancels the wait for the hand-over.</param>
    public static async Task<T> OnUiThreadAsync<T>(ControlSession session, Func<Task<T>> work, CancellationToken token)
    {
        T result = default!;
        try
        {
            await session.Dispatcher.InvokeAsync(async () => result = await work(), DispatchTimeout, token);
        }
        catch (UiDispatchTimeoutException)
        {
            throw ControlErrors.Make(ControlErrors.UiUnavailable, "The UI thread did not start the page change; nothing was changed.");
        }

        return result;
    }

    /// <summary>
    /// The devices the app UI uses right now (JSON array of ids), or null when the probe cannot tell.
    /// </summary>
    /// <param name="session">Provides the probe.</param>
    /// <param name="time">Clock for the probe timeout.</param>
    /// <param name="token">Cancellation.</param>
    public static async Task<JsonArray?> DevicesInUseAsync(ControlSession session, TimeProvider time, CancellationToken token)
    {
        try
        {
            var ids = await session.Probe.GetDeviceIdsInUseAsync(token).WaitAsync(ProbeTimeout, time, token);
            return ids is null ? null : new JsonArray(ids.Order(StringComparer.Ordinal).Select(id => (JsonNode)id).ToArray());
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // Unknown is an answer too: the caller reports null instead of failing the whole tool.
            return null;
        }
    }

    private static void Set(JsonObject json, string name, string? value)
    {
        if (value is not null)
        {
            json[name] = value;
        }
    }

    private static void Set(JsonObject json, string name, int? value)
    {
        if (value is not null)
        {
            json[name] = value;
        }
    }
}
