// Core seam for external storage of creations and sequences (e.g. a git repository): the list pages and the
// repository browser talk only to this interface, a bolt-on module provides the real implementation.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement.Sharing;

namespace BrickController2.CreationManagement.Sync;

/// <summary>
/// Optional synchronization of creations and sequences with an external store. The default implementation
/// (<see cref="NullItemSyncService"/>) is inactive, so the pages show nothing extra until a module replaces it.
/// </summary>
public interface IItemSyncService
{
    /// <summary>
    /// Whether a store is configured; when false the list pages hide badges and the swipe action.
    /// </summary>
    bool IsActive { get; }

    /// <summary>
    /// Counter that grows whenever badges may have changed (bindings use it to refresh the list rows).
    /// </summary>
    int Version { get; }

    /// <summary>
    /// Raised when <see cref="Version"/> changed (may come from a background thread).
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Title of the swipe action ("Repository").
    /// </summary>
    string ActionTitle { get; }

    /// <summary>
    /// Text of the refresh button of the repository browser.
    /// </summary>
    string RefreshTitle { get; }

    /// <summary>
    /// Text shown by the repository browser when the repository holds no items.
    /// </summary>
    string EmptyText { get; }

    /// <summary>
    /// Short state text of an item shown on its row; empty for "show nothing".
    /// </summary>
    /// <param name="item">A creation or a sequence.</param>
    string GetBadge(IShareable item);

    /// <summary>
    /// Re-reads the local side of all items (no network); called when a list page appears.
    /// </summary>
    /// <param name="token">Cancellation.</param>
    Task RefreshAsync(CancellationToken token);

    /// <summary>
    /// Runs the one sensible action for the item's state (upload, update, resolve a conflict).
    /// </summary>
    /// <param name="item">A creation or a sequence.</param>
    /// <param name="token">Cancellation (closes open dialogs).</param>
    Task RunPrimaryActionAsync(IShareable item, CancellationToken token);

    /// <summary>
    /// Reads the repository and describes what is in it (for the repository browser).
    /// </summary>
    /// <param name="token">Cancellation.</param>
    Task<RepositoryListing> ListRepositoryAsync(CancellationToken token);

    /// <summary>
    /// Runs one action of a browser row.
    /// </summary>
    /// <param name="entry">The row.</param>
    /// <param name="action">One of <see cref="RepositoryEntry.Actions"/>.</param>
    /// <param name="token">Cancellation (closes open dialogs).</param>
    Task RunEntryActionAsync(RepositoryEntry entry, RepositoryEntryAction action, CancellationToken token);
}

/// <summary>
/// One action offered for a browser row. <see cref="ToString"/> is the title, so selection dialogs show it.
/// </summary>
/// <param name="Id">Identifier the service understands.</param>
/// <param name="Title">Translated title.</param>
public sealed record RepositoryEntryAction(string Id, string Title)
{
    /// <inheritdoc />
    public override string ToString() => Title;
}

/// <summary>
/// One row of the repository browser.
/// </summary>
/// <param name="Id">Identifier the service understands (the repository path).</param>
/// <param name="Name">Name shown on the row.</param>
/// <param name="StateText">Translated state ("Only in repository", "Changed locally", ...).</param>
/// <param name="Actions">Actions offered for the row.</param>
public sealed record RepositoryEntry(string Id, string Name, string StateText, IReadOnlyList<RepositoryEntryAction> Actions);

/// <summary>
/// Content of the repository browser.
/// </summary>
/// <param name="Header">Header line (repository, branch, time of the check).</param>
/// <param name="Creations">Rows of the creations section.</param>
/// <param name="Sequences">Rows of the sequences section.</param>
public sealed record RepositoryListing(string Header, IReadOnlyList<RepositoryEntry> Creations, IReadOnlyList<RepositoryEntry> Sequences);
