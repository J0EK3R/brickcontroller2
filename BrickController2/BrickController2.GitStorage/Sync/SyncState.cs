// The state of one item compared with the repository, and the pure function that computes it.
using System;

namespace BrickController2.GitStorage.Sync;

/// <summary>
/// State mark of an item. Each state is shown with a glyph AND a text (never colour alone).
/// </summary>
public enum SyncState
{
    /// <summary>Remote state not known yet (not checked in this session).</summary>
    Unknown,

    /// <summary>The item is not in the repository.</summary>
    NotInRepo,

    /// <summary>The item is the same locally and in the repository.</summary>
    UpToDate,

    /// <summary>Only the local item changed since the last sync.</summary>
    ChangedLocally,

    /// <summary>Only the repository file changed since the last sync.</summary>
    ChangedInRepo,

    /// <summary>Both changed differently (or a same-named file exists that was never synced).</summary>
    Conflict,

    /// <summary>The item was synced before but the file is gone from the repository.</summary>
    DeletedInRepo,
}

/// <summary>
/// The three-way comparison of local content, last synced content and repository content.
/// </summary>
public static class SyncStateCalculator
{
    /// <summary>
    /// Computes the state.
    /// </summary>
    /// <param name="localSha">Blob hash of the current local export.</param>
    /// <param name="baseSha">Blob hash at the last sync; null when the item was never linked.</param>
    /// <param name="remoteSha">Blob hash of the file at the item's path in the repository; null when absent.</param>
    /// <param name="remoteKnown">False when no repository state has been read yet.</param>
    public static SyncState Compute(string localSha, string? baseSha, string? remoteSha, bool remoteKnown)
    {
        if (!remoteKnown)
        {
            return SyncState.Unknown;
        }

        if (baseSha is null)
        {
            // never linked: a free path is simply "not in repo"; an existing file is a conflict unless it is identical
            if (remoteSha is null)
            {
                return SyncState.NotInRepo;
            }

            return remoteSha == localSha ? SyncState.UpToDate : SyncState.Conflict;
        }

        if (remoteSha is null)
        {
            return SyncState.DeletedInRepo;
        }

        var localChanged = !string.Equals(localSha, baseSha, StringComparison.Ordinal);
        var remoteChanged = !string.Equals(remoteSha, baseSha, StringComparison.Ordinal);
        return (localChanged, remoteChanged) switch
        {
            (false, false) => SyncState.UpToDate,
            (true, false) => SyncState.ChangedLocally,
            (false, true) => SyncState.ChangedInRepo,
            _ => remoteSha == localSha ? SyncState.UpToDate : SyncState.Conflict,
        };
    }
}
