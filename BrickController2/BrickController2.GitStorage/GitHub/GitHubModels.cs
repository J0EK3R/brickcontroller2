// Plain data types of the GitHub client.
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.GitStorage.GitHub;

/// <summary>
/// Owner and name of a repository.
/// </summary>
/// <param name="Owner">Account or organization.</param>
/// <param name="Name">Repository name.</param>
public sealed record RepoRef(string Owner, string Name)
{
    /// <inheritdoc />
    public override string ToString() => $"{Owner}/{Name}";

    /// <summary>
    /// Parses <c>owner/name</c> or a pasted <c>https://github.com/owner/name(.git)</c> URL.
    /// </summary>
    /// <param name="text">Text typed by the user.</param>
    /// <param name="repo">The parsed repository.</param>
    /// <returns>False when the text is not a valid repository.</returns>
    public static bool TryParse(string? text, out RepoRef repo)
    {
        repo = new RepoRef(string.Empty, string.Empty);
        var value = (text ?? string.Empty).Trim();
        foreach (var prefix in new[] { "https://github.com/", "http://github.com/", "github.com/" })
        {
            if (value.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(prefix.Length);
                break;
            }
        }

        value = value.TrimEnd('/');
        if (value.EndsWith(".git", System.StringComparison.OrdinalIgnoreCase))
        {
            value = value.Substring(0, value.Length - 4);
        }

        var parts = value.Split('/');
        if (parts.Length != 2 || !IsOwner(parts[0]) || !IsName(parts[1]))
        {
            return false;
        }

        repo = new RepoRef(parts[0], parts[1]);
        return true;
    }

    private static bool IsOwner(string text) => text.Length is > 0 and <= 100 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static bool IsName(string text) => text.Length is > 0 and <= 100 && text != "." && text != ".." && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

/// <summary>
/// What the connect check learned about a repository.
/// </summary>
/// <param name="DefaultBranch">Default branch name.</param>
/// <param name="IsPrivate">False for public repositories.</param>
/// <param name="IsArchived">Archived repositories are read-only.</param>
/// <param name="CanPush">Push permission of the token when GitHub reports it; null if unknown.</param>
public sealed record RepoInfo(string DefaultBranch, bool IsPrivate, bool IsArchived, bool? CanPush);

/// <summary>
/// The state of the branch head, reduced to what BC2 needs: the commit, its tree and the blobs below <c>bc2/</c>.
/// </summary>
/// <param name="CommitSha">Head commit.</param>
/// <param name="TreeSha">Root tree of the head commit.</param>
/// <param name="Files">Full path (<c>bc2/...</c>) to blob hash of every file below <c>bc2/</c>.</param>
public sealed record RepoSnapshot(string CommitSha, string TreeSha, IReadOnlyDictionary<string, string> Files)
{
    /// <summary>
    /// Blob hash at a path, or null when the file does not exist.
    /// </summary>
    /// <param name="path">Full path.</param>
    public string? Sha(string path) => Files.TryGetValue(path, out var sha) ? sha : null;
}

/// <summary>
/// One file change of a commit. The precondition protects against overwriting what another device or app changed.
/// </summary>
/// <param name="Path">Full path below <c>bc2/</c>.</param>
/// <param name="Content">New text, or null to delete the file.</param>
/// <param name="CheckExpected">True to verify the file's current blob hash before writing.</param>
/// <param name="ExpectedSha">Blob hash the file must have; null means the file must not exist yet.</param>
/// <param name="Bytes">New binary content (an image); when set, <paramref name="Content"/> is null. Both null = delete.</param>
public sealed record FileChange(string Path, string? Content, bool CheckExpected, string? ExpectedSha, byte[]? Bytes = null)
{
    /// <summary>
    /// True when the change removes the file.
    /// </summary>
    public bool IsDelete => Content is null && Bytes is null;

    /// <summary>
    /// The git blob hash the file has after this change; null for a delete.
    /// </summary>
    public string? NewSha => Bytes is not null
        ? Serialization.ItemSerializer.BlobSha(Bytes)
        : Content is null ? null : Serialization.ItemSerializer.BlobSha(Content);

    /// <summary>
    /// Creates or replaces a binary file without checking its current content (derived data such as the QR image).
    /// </summary>
    /// <param name="path">Full path.</param>
    /// <param name="bytes">New content.</param>
    public static FileChange OverwriteBytes(string path, byte[] bytes) => new(path, null, false, null, bytes);

    /// <summary>
    /// Creates or updates a file; fails with a conflict when its current hash differs from <paramref name="expectedSha"/>.
    /// </summary>
    /// <param name="path">Full path.</param>
    /// <param name="content">New text.</param>
    /// <param name="expectedSha">Current blob hash, or null if the file must not exist.</param>
    public static FileChange Write(string path, string content, string? expectedSha) => new(path, content, true, expectedSha);

    /// <summary>
    /// Creates or replaces a file without checking its current content (the user chose to overwrite, or it is the marker).
    /// </summary>
    /// <param name="path">Full path.</param>
    /// <param name="content">New text.</param>
    public static FileChange Overwrite(string path, string content) => new(path, content, false, null);

    /// <summary>
    /// Deletes a file without checking its current content (the user chose to delete anyway).
    /// </summary>
    /// <param name="path">Full path.</param>
    public static FileChange DeleteAny(string path) => new(path, null, false, null);

    /// <summary>
    /// Deletes a file; fails with a conflict when its current hash differs from <paramref name="expectedSha"/>.
    /// </summary>
    /// <param name="path">Full path.</param>
    /// <param name="expectedSha">Blob hash the file must have.</param>
    public static FileChange Delete(string path, string expectedSha) => new(path, null, true, expectedSha);
}

/// <summary>
/// Result of a commit attempt.
/// </summary>
/// <param name="Committed">True when a new commit was created (false for "nothing to do" and conflicts).</param>
/// <param name="ConflictPath">Path whose content differs from the expectation; null when there is no conflict.</param>
/// <param name="ConflictSha">Blob hash found at <see cref="ConflictPath"/> (null: the file is absent).</param>
/// <param name="Snapshot">The head the result is based on (after the commit when one was made).</param>
public sealed record CommitOutcome(bool Committed, string? ConflictPath, string? ConflictSha, RepoSnapshot Snapshot)
{
    /// <summary>
    /// True when a precondition failed and nothing was written.
    /// </summary>
    public bool IsConflict => ConflictPath is not null;
}
