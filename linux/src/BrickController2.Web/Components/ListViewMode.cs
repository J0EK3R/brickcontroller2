// ListViewMode: the eight views of the "View" menu (same set and order as the Windows Explorer) and their menu metadata.
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.Web.Components;

/// <summary>
/// The views a list page can show its items in. The order is the order of the menu.
/// </summary>
public enum ListViewMode
{
    /// <summary>
    /// Very large pictures with the name below.
    /// </summary>
    ExtraLarge,

    /// <summary>
    /// Large pictures with the name below.
    /// </summary>
    Large,

    /// <summary>
    /// Medium pictures with the name below.
    /// </summary>
    Medium,

    /// <summary>
    /// Small pictures left of the name, many columns.
    /// </summary>
    Small,

    /// <summary>
    /// Compact one-line entries in columns.
    /// </summary>
    List,

    /// <summary>
    /// Table with sortable columns.
    /// </summary>
    Details,

    /// <summary>
    /// Card with picture, name, type, state and the actions.
    /// </summary>
    Tiles,

    /// <summary>
    /// Wide row with picture, name and all details.
    /// </summary>
    Content,
}

/// <summary>
/// Menu entry of a view: its label, icon name (see <c>Icon.razor</c>) and the CSS class / storage value.
/// </summary>
/// <param name="Mode">The view.</param>
/// <param name="Label">Text in the menu.</param>
/// <param name="Icon">Icon name.</param>
/// <param name="Key">Stable lower-case key: stored in the browser, used as <c>lv-&lt;key&gt;</c> CSS class and <c>data-view</c>.</param>
public sealed record ListViewInfo(ListViewMode Mode, string Label, string Icon, string Key)
{
    /// <summary>
    /// All views in menu order.
    /// </summary>
    public static IReadOnlyList<ListViewInfo> All { get; } =
    [
        new(ListViewMode.ExtraLarge, "Extra large icons", "view-xl", "xl"),
        new(ListViewMode.Large, "Large icons", "view-l", "large"),
        new(ListViewMode.Medium, "Medium icons", "view-m", "medium"),
        new(ListViewMode.Small, "Small icons", "view-s", "small"),
        new(ListViewMode.List, "List", "view-list", "list"),
        new(ListViewMode.Details, "Details", "view-details", "details"),
        new(ListViewMode.Tiles, "Tiles", "view-tiles", "tiles"),
        new(ListViewMode.Content, "Content", "view-content", "content"),
    ];

    /// <summary>
    /// The entry of a view.
    /// </summary>
    /// <param name="mode">The view.</param>
    public static ListViewInfo Of(ListViewMode mode) => All.First(i => i.Mode == mode);

    /// <summary>
    /// Finds a view by its stored key; null when the key is unknown (a stale or edited browser value).
    /// </summary>
    /// <param name="key">The stored key.</param>
    public static ListViewMode? FromKey(string? key) => All.FirstOrDefault(i => i.Key == key)?.Mode;
}

/// <summary>
/// One column of the Details view. The first column (picture and name) is always there and is not described here.
/// </summary>
/// <typeparam name="TItem">The item type of the list.</typeparam>
/// <param name="Header">Column title.</param>
/// <param name="Text">Cell text (also the fallback when no <paramref name="Cell"/> is given).</param>
/// <param name="SortKey">Value to sort by; null makes the column not sortable.</param>
/// <param name="Mono">Show the text in the monospace font (addresses).</param>
/// <param name="Cell">Optional custom cell content (badges).</param>
public sealed record ListColumn<TItem>(
    string Header,
    Func<TItem, string> Text,
    Func<TItem, IComparable?>? SortKey = null,
    bool Mono = false,
    Microsoft.AspNetCore.Components.RenderFragment<TItem>? Cell = null);
