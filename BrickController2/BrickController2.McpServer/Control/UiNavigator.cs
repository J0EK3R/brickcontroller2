// Seam between the navigate / get_ui_state tools and the MAUI page stack.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.ViewModels;
using Microsoft.Maui.Controls;
using Device = BrickController2.DeviceManagement.Device;

namespace BrickController2.McpServer.Control;

/// <summary>
/// The pages the <c>navigate</c> tool can open (an explicit whitelist, one mapping per page, no reflection).
/// </summary>
public enum OpenPageKind
{
    /// <summary>
    /// The app settings page.
    /// </summary>
    Settings,

    /// <summary>
    /// The device list.
    /// </summary>
    Devices,

    /// <summary>
    /// The page of one device.
    /// </summary>
    Device,

    /// <summary>
    /// The settings page of one device.
    /// </summary>
    DeviceSettings,

    /// <summary>
    /// The channel setup page (opened as channel test, so it cannot save into a creation).
    /// </summary>
    ChannelSetup,

    /// <summary>
    /// The page of one creation.
    /// </summary>
    Creation,

    /// <summary>
    /// The player of one creation.
    /// </summary>
    Player,
}

/// <summary>
/// One open page as the tools report it. Only public members of the view models are read.
/// </summary>
/// <param name="Page">Whitelist name of the page (see <see cref="OpenPageKind"/>), or the view model name without suffix.</param>
/// <param name="ViewModel">Type name of the view model.</param>
/// <param name="Modal">Whether the page is shown modally.</param>
/// <param name="Index">Position in the list, 0 = top page.</param>
/// <param name="DeviceId">Device of a device, device settings or channel setup page.</param>
/// <param name="Channel">Channel of a channel setup page.</param>
/// <param name="Creation">Name of the creation of a creation page or player.</param>
/// <param name="CreationId">Id of that creation.</param>
/// <param name="Profile">Active controller profile of a player (or the profile of a profile page).</param>
/// <param name="DeviceIds">Every device the page may connect (player: all devices of the creation).</param>
public sealed record UiPage(
    string Page,
    string ViewModel,
    bool Modal,
    int Index,
    string? DeviceId = null,
    int? Channel = null,
    string? Creation = null,
    int? CreationId = null,
    string? Profile = null,
    IReadOnlyList<string>? DeviceIds = null);

/// <summary>
/// A validated, fully resolved request to open one page (ids are already looked up).
/// </summary>
/// <param name="Kind">The page.</param>
/// <param name="Device">Device of the device based pages.</param>
/// <param name="Action">Unsaved action of the channel setup page.</param>
/// <param name="Creation">Creation of the creation page and player.</param>
/// <param name="Profile">Controller profile for the player (null = the first one).</param>
public sealed record OpenPageRequest(OpenPageKind Kind, Device? Device = null, ControllerAction? Action = null, Creation? Creation = null, ControllerProfile? Profile = null);

/// <summary>
/// Reads and changes the page stack. Every member must run on the UI thread (the tools call it through
/// <see cref="IUiDispatcher"/>). Closing is page by page so each page gets its own disappearing (and so its cleanup).
/// </summary>
public interface IUiNavigator
{
    /// <summary>
    /// The open pages, top page first, the start page last.
    /// </summary>
    IReadOnlyList<UiPage> GetPages();

    /// <summary>
    /// Closes the top page (a modal page first). Does nothing on the start page.
    /// </summary>
    /// <param name="closed">Receives each page right after it was closed (also when a later step throws).</param>
    Task CloseTopAsync(IList<UiPage> closed);

    /// <summary>
    /// Closes every page except the start page, top down.
    /// </summary>
    /// <param name="closed">Receives each page right after it was closed (also when a later step throws).</param>
    Task CloseToRootAsync(IList<UiPage> closed);

    /// <summary>
    /// Opens a whitelisted page on the navigation stack.
    /// </summary>
    /// <param name="request">The resolved request.</param>
    Task OpenAsync(OpenPageRequest request);
}

/// <summary>
/// MAUI implementation: <c>Application.Current.Windows[0].Page.Navigation</c> for reading and popping, the app's own
/// <see cref="INavigationService"/> for opening (so view models and pages are built exactly like the app does).
/// Core <c>PopToRootAsync</c> is not used: it may only notify the visible page, which would leave the other pages
/// (and their devices) without cleanup.
/// </summary>
public sealed class MauiUiNavigator : IUiNavigator
{
    private readonly INavigationService _navigation;

    /// <summary>
    /// Creates the navigator.
    /// </summary>
    /// <param name="navigation">The app navigation service.</param>
    public MauiUiNavigator(INavigationService navigation)
    {
        _navigation = navigation;
    }

    /// <inheritdoc />
    public IReadOnlyList<UiPage> GetPages()
        => Entries(RootPage()).Select((e, i) => UiPageDescriber.Describe(e.Page.BindingContext, e.Modal, i)).ToList();

    /// <inheritdoc />
    public async Task CloseTopAsync(IList<UiPage> closed)
    {
        var root = RootPage();
        var entries = Entries(root);
        if (entries.Count > 1)
        {
            await PopOneAsync(root, entries, closed);
        }
    }

    /// <inheritdoc />
    public async Task CloseToRootAsync(IList<UiPage> closed)
    {
        var root = RootPage();
        var entries = Entries(root);

        // Hard cap: the stack can never legitimately need more pops than it had pages (plus a few for pages that opened meanwhile).
        for (var cap = entries.Count + 10; entries.Count > 1 && cap > 0; cap--)
        {
            await PopOneAsync(root, entries, closed);
            entries = Entries(root);
        }
    }

    /// <inheritdoc />
    public Task OpenAsync(OpenPageRequest request) => request.Kind switch
    {
        OpenPageKind.Settings => _navigation.NavigateToAsync<SettingsPageViewModel>(),
        OpenPageKind.Devices => _navigation.NavigateToAsync<DeviceListPageViewModel>(),
        OpenPageKind.Device => _navigation.NavigateToAsync<DevicePageViewModel>(new NavigationParameters(("device", request.Device!))),
        OpenPageKind.DeviceSettings => _navigation.NavigateToAsync<DeviceSettingsPageViewModel>(new NavigationParameters(("device", request.Device!))),
        OpenPageKind.ChannelSetup => _navigation.NavigateToAsync<ChannelSetupPageViewModel>(new NavigationParameters(
            ("device", request.Device!), ("controlleraction", request.Action!), ("ischanneltest", true))),
        OpenPageKind.Creation => _navigation.NavigateToAsync<CreationPageViewModel>(new NavigationParameters(("creation", request.Creation!))),
        OpenPageKind.Player => _navigation.NavigateToAsync<PlayerPageViewModel>(OpenPlayerParameters(request)),
        _ => throw new ArgumentOutOfRangeException(nameof(request), request.Kind, "Page is not on the whitelist."),
    };

    // Player parameters; "profile" is left out when none was asked for (the page then takes its first profile).
    private static NavigationParameters OpenPlayerParameters(OpenPageRequest request) => request.Profile is null
        ? new NavigationParameters(("creation", request.Creation!))
        : new NavigationParameters(("creation", request.Creation!), ("profile", request.Profile));

    // One stack entry: the page, whether it is modal and (for a modal NavigationPage) the NavigationPage holding it.
    private sealed record Entry(Page Page, bool Modal, NavigationPage? ModalHost);

    // The window page (a NavigationPage in this app); throws when the app has no window yet.
    private static Page RootPage()
        => Application.Current?.Windows.FirstOrDefault()?.Page ?? throw new InvalidOperationException("The app has no window page.");

    // Pages top first: modal pages (a modal NavigationPage contributes its own stack), then the navigation stack.
    private static List<Entry> Entries(Page root)
    {
        var entries = new List<Entry>();
        foreach (var modal in root.Navigation.ModalStack.Reverse())
        {
            if (modal is NavigationPage host && host.Navigation.NavigationStack.Count > 0)
            {
                entries.AddRange(host.Navigation.NavigationStack.Reverse().Select(p => new Entry(p, true, host)));
            }
            else
            {
                entries.Add(new Entry(modal, true, null));
            }
        }

        entries.AddRange(root.Navigation.NavigationStack.Reverse().Select(p => new Entry(p, false, null)));
        return entries;
    }

    // Pops the top entry without animation and checks that the stack really shrank (no endless loops on a stuck page).
    private static async Task PopOneAsync(Page root, List<Entry> entries, IList<UiPage> closed)
    {
        var top = entries[0];
        var description = UiPageDescriber.Describe(top.Page.BindingContext, top.Modal, 0);
        if (!top.Modal)
        {
            await root.Navigation.PopAsync(false);
        }
        else if (top.ModalHost is { } host && host.Navigation.NavigationStack.Count > 1)
        {
            // Inner page of a modal NavigationPage: the modal itself stays until its last inner page is gone.
            await host.PopAsync(false);
        }
        else
        {
            await root.Navigation.PopModalAsync(false);
        }

        if (Entries(root).Count >= entries.Count)
        {
            throw new InvalidOperationException($"The page '{description.ViewModel}' did not close.");
        }

        closed.Add(description);
    }
}
