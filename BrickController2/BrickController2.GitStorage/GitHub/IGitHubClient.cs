// Contract of the GitHub access used by the sync service (faked in tests).
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.GitStorage.GitHub;

/// <summary>
/// The few GitHub operations git storage needs. All calls are on demand; nothing polls.
/// </summary>
public interface IGitHubClient
{
    /// <summary>
    /// Connect check: does the repository exist and what is it (default branch, private, archived, writable).
    /// </summary>
    /// <param name="repo">The repository.</param>
    /// <param name="token">Cancellation.</param>
    Task<RepoInfo> GetRepositoryAsync(RepoRef repo, CancellationToken token);

    /// <summary>
    /// Reads the head of a branch and the files below <c>bc2/</c>.
    /// </summary>
    /// <param name="repo">The repository.</param>
    /// <param name="branch">The branch.</param>
    /// <param name="token">Cancellation.</param>
    /// <returns>The snapshot, or null when the repository has no commit yet.</returns>
    Task<RepoSnapshot?> GetSnapshotAsync(RepoRef repo, string branch, CancellationToken token);

    /// <summary>
    /// Downloads one file by its blob hash.
    /// </summary>
    /// <param name="repo">The repository.</param>
    /// <param name="blobSha">Blob hash from a snapshot.</param>
    /// <param name="token">Cancellation.</param>
    /// <returns>The raw bytes.</returns>
    Task<byte[]> GetBlobAsync(RepoRef repo, string blobSha, CancellationToken token);

    /// <summary>
    /// Reads only the head of a branch (one request): the commit hash, or null when the branch has no commit yet.
    /// </summary>
    /// <param name="repo">The repository.</param>
    /// <param name="branch">The branch.</param>
    /// <param name="token">Cancellation.</param>
    Task<string?> GetHeadAsync(RepoRef repo, string branch, CancellationToken token);

    /// <summary>
    /// Writes the changes as ONE normal commit on top of the current head (never forced). The preconditions of the
    /// changes are checked against the current head first; a head that moved only in other files is followed silently.
    /// </summary>
    /// <param name="repo">The repository.</param>
    /// <param name="branch">The branch.</param>
    /// <param name="changes">The changes; every path must be below <c>bc2/</c>.</param>
    /// <param name="message">Commit message.</param>
    /// <param name="token">Cancellation.</param>
    /// <param name="known">
    /// A snapshot the caller read a moment ago. The first attempt is built on it without reading the repository again:
    /// the final ref update is never forced, so a head that moved meanwhile is rejected (422) and the commit is retried
    /// on a fresh read, which then also runs the precondition checks. Null reads the head first.
    /// </param>
    Task<CommitOutcome> CommitAsync(RepoRef repo, string branch, System.Collections.Generic.IReadOnlyList<FileChange> changes, string message, CancellationToken token, RepoSnapshot? known = null);

    /// <summary>
    /// Creates the first commit of an empty repository by adding <c>bc2/bc2.json</c>.
    /// </summary>
    /// <param name="repo">The repository.</param>
    /// <param name="branch">The branch to create.</param>
    /// <param name="token">Cancellation.</param>
    Task BootstrapEmptyAsync(RepoRef repo, string branch, CancellationToken token);
}
