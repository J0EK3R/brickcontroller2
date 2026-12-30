// Default of the sync seam: nothing is configured, nothing is shown.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement.Sharing;

namespace BrickController2.CreationManagement.Sync;

/// <summary>
/// Inactive <see cref="IItemSyncService"/>; the list pages hide all sync elements while it is registered.
/// </summary>
public sealed class NullItemSyncService : IItemSyncService
{
    /// <inheritdoc />
    public bool IsActive => false;

    /// <inheritdoc />
    public int Version => 0;

    /// <inheritdoc />
    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public string ActionTitle => string.Empty;

    /// <inheritdoc />
    public string RefreshTitle => string.Empty;

    /// <inheritdoc />
    public string EmptyText => string.Empty;

    /// <inheritdoc />
    public string GetBadge(IShareable item) => string.Empty;

    /// <inheritdoc />
    public Task RefreshAsync(CancellationToken token) => Task.CompletedTask;

    /// <inheritdoc />
    public Task RunPrimaryActionAsync(IShareable item, CancellationToken token) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<RepositoryListing> ListRepositoryAsync(CancellationToken token)
        => Task.FromResult(new RepositoryListing(string.Empty, Array.Empty<RepositoryEntry>(), Array.Empty<RepositoryEntry>()));

    /// <inheritdoc />
    public Task RunEntryActionAsync(RepositoryEntry entry, RepositoryEntryAction action, CancellationToken token) => Task.CompletedTask;
}
