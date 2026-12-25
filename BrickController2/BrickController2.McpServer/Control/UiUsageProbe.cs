// Detects which devices, creations and sequences a page or the player uses right now.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.UI.ViewModels;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Tells which device ids are in use by the UI (best effort). The core has no API for this, so the MAUI implementation
/// reads the public members of the view models on the page stack.
/// </summary>
public interface IUiUsageProbe
{
    /// <summary>
    /// Whether the probe can see pages at all (reported by <c>app_info</c>).
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Ids of the devices used by open device pages, channel setup pages and players. Throws or returns null when unknown.
    /// </summary>
    /// <param name="token">Cancellation.</param>
    Task<IReadOnlySet<string>?> GetDeviceIdsInUseAsync(CancellationToken token);

    /// <summary>
    /// The creations and sequences that pages edit or play. The default (hosts without pages, test fakes) is "none open".
    /// Throws when the pages cannot be read; callers must then refuse to change anything.
    /// </summary>
    /// <param name="token">Cancellation.</param>
    Task<UiOpenItems> GetOpenItemsAsync(CancellationToken token) => Task.FromResult(UiOpenItems.None);
}

/// <summary>
/// Reads <c>Application.Current.Windows[*].Page.Navigation</c> (navigation and modal stack) on the UI thread and maps the
/// binding contexts. All pages of the stack count: a covered page may be stale, and refusing is the safe error.
/// <c>ControllerActionPageViewModel</c> is ignored on purpose, it only borrows a connection.
/// </summary>
public sealed class MauiUiUsageProbe : IUiUsageProbe
{
    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <inheritdoc />
    public Task<IReadOnlySet<string>?> GetDeviceIdsInUseAsync(CancellationToken token)
        => MainThread.InvokeOnMainThreadAsync<IReadOnlySet<string>?>(Collect).WaitAsync(token);

    /// <inheritdoc />
    public Task<UiOpenItems> GetOpenItemsAsync(CancellationToken token)
        => MainThread.InvokeOnMainThreadAsync(CollectOpenItems).WaitAsync(token);

    // Runs on the UI thread: same page stack walk as the device probe, mapped to creation and sequence ids.
    private static UiOpenItems CollectOpenItems()
    {
        var edited = new HashSet<int>();
        var played = new HashSet<int>();
        var sequences = new HashSet<int>();
        foreach (var page in EnumeratePages())
        {
            switch (page?.BindingContext)
            {
                case CreationPageViewModel creation:
                    edited.Add(creation.Creation.Id);
                    break;
                case ControllerProfilePageViewModel profile:
                    edited.Add(profile.ControllerProfile.CreationId);
                    break;
                case PlayerPageViewModel player:
                    played.Add(player.Creation.Id);
                    break;
                case SequenceEditorPageViewModel editor:
                    sequences.Add(editor.OriginalSequence.Id);
                    break;
            }
        }

        return new UiOpenItems(edited, played, sequences);
    }

    // Navigation and modal stack of every window plus the window page itself.
    private static IEnumerable<Page?> EnumeratePages()
    {
        foreach (var window in Application.Current?.Windows ?? [])
        {
            var navigation = window.Page?.Navigation;
            foreach (var page in (navigation?.NavigationStack ?? []).Concat(navigation?.ModalStack ?? []).Append(window.Page))
            {
                yield return page;
            }
        }
    }

    // Runs on the UI thread.
    private static IReadOnlySet<string> Collect()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var windows = Application.Current?.Windows;
        if (windows is null)
        {
            return ids;
        }

        foreach (var window in windows)
        {
            var navigation = window.Page?.Navigation;
            var pages = (navigation?.NavigationStack ?? []).Concat(navigation?.ModalStack ?? []).Append(window.Page);
            foreach (var page in pages)
            {
                AddDeviceIds(ids, page?.BindingContext);
            }
        }

        return ids;
    }

    // Maps one binding context to the devices it uses.
    private static void AddDeviceIds(HashSet<string> ids, object? viewModel)
    {
        switch (viewModel)
        {
            case DevicePageViewModel device:
                ids.Add(device.Device.Id);
                break;
            case ChannelSetupPageViewModel setup:
                ids.Add(setup.Device.Id);
                break;
            case PlayerPageViewModel player:
                ids.UnionWith(player.Creation.GetDeviceIds());
                break;
        }
    }
}
