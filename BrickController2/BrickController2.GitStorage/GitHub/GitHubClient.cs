// HttpClient based implementation of the Git Data API calls (no third-party library).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Serialization;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BrickController2.GitStorage.GitHub;

/// <summary>
/// Talks to <c>api.github.com</c>. Writes use the Git Data API: a tree with <c>base_tree</c> (so foreign files stay
/// untouched), a commit on the current head and a NON-forced ref update. The token is sent only in the
/// <c>Authorization</c> header to the fixed base address; the log gets method, path and status only.
/// </summary>
public sealed class GitHubClient : IGitHubClient
{
    /// <summary>
    /// The only host that receives the token.
    /// </summary>
    public static readonly Uri BaseAddress = new("https://api.github.com/");

    private const int MaxCommitAttempts = 4;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<string>> _tokenProvider;
    private readonly Func<string, CancellationToken, Task<bool>>? _refreshAfterUnauthorized;
    private readonly ILogger? _logger;
    private readonly TimeSpan _retryDelay;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">Client whose handler does not follow redirects (the factory in the module sets that up).</param>
    /// <param name="tokenProvider">Returns the current access token (may refresh it).</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="retryDelay">Base delay between commit retries (tests pass zero).</param>
    /// <param name="refreshAfterUnauthorized">Called once with the rejected token after a 401; true means a new token exists and the call is repeated.</param>
    public GitHubClient(
        HttpClient http,
        Func<CancellationToken, Task<string>> tokenProvider,
        ILogger? logger = null,
        TimeSpan? retryDelay = null,
        Func<string, CancellationToken, Task<bool>>? refreshAfterUnauthorized = null)
    {
        _refreshAfterUnauthorized = refreshAfterUnauthorized;
        _http = http;
        _tokenProvider = tokenProvider;
        _logger = logger;
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(250);
    }

    /// <inheritdoc />
    public async Task<RepoInfo> GetRepositoryAsync(RepoRef repo, CancellationToken token)
    {
        var json = await SendAsync(HttpMethod.Get, RepoUrl(repo, string.Empty), null, token);
        return new RepoInfo(
            (string?)json["default_branch"] ?? "main",
            (bool?)json["private"] ?? true,
            (bool?)json["archived"] ?? false,
            (bool?)json["permissions"]?["push"]);
    }

    /// <inheritdoc />
    public async Task<string?> GetHeadAsync(RepoRef repo, string branch, CancellationToken token)
    {
        try
        {
            var reference = await SendAsync(HttpMethod.Get, RepoUrl(repo, "/git/ref/heads/" + EscapePath(branch)), null, token);
            return (string)reference["object"]!["sha"]!;
        }
        catch (GitHubApiException exception) when (exception.Failure == GitHubFailure.EmptyRepository || exception.StatusCode == 409)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<RepoSnapshot?> GetSnapshotAsync(RepoRef repo, string branch, CancellationToken token)
    {
        string commitSha;
        try
        {
            var reference = await SendAsync(HttpMethod.Get, RepoUrl(repo, "/git/ref/heads/" + EscapePath(branch)), null, token);
            commitSha = (string)reference["object"]!["sha"]!;
        }
        catch (GitHubApiException exception) when (exception.Failure == GitHubFailure.EmptyRepository || exception.StatusCode == 409)
        {
            return null;
        }
        catch (GitHubApiException exception) when (exception.StatusCode == 404)
        {
            // the repository answered the connect check, so a 404 here means the branch is missing
            throw new GitHubApiException(GitHubFailure.BranchNotFound, 404, "Branch not found: " + branch);
        }

        var commit = await SendAsync(HttpMethod.Get, RepoUrl(repo, "/git/commits/" + commitSha), null, token);
        var treeSha = (string)commit["tree"]!["sha"]!;

        // Read the root tree flat, then only our own subtree recursively: the rest of the repository does not matter.
        var root = await SendAsync(HttpMethod.Get, RepoUrl(repo, "/git/trees/" + treeSha), null, token);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var bc2 = ((JArray)root["tree"]!).FirstOrDefault(e => (string?)e["path"] == "bc2" && (string?)e["type"] == "tree");
        if (bc2 is not null)
        {
            var subtree = await SendAsync(HttpMethod.Get, RepoUrl(repo, "/git/trees/" + (string)bc2["sha"]! + "?recursive=1"), null, token);
            if ((bool?)subtree["truncated"] == true)
            {
                throw new GitHubApiException(GitHubFailure.Other, 200, "The bc2 folder of the repository is too large to list.");
            }

            foreach (var entry in (JArray)subtree["tree"]!)
            {
                if ((string?)entry["type"] == "blob")
                {
                    files[RepoLayout.Prefix + (string)entry["path"]!] = (string)entry["sha"]!;
                }
            }
        }

        return new RepoSnapshot(commitSha, treeSha, files);
    }

    /// <inheritdoc />
    public async Task<byte[]> GetBlobAsync(RepoRef repo, string blobSha, CancellationToken token)
    {
        var json = await SendAsync(HttpMethod.Get, RepoUrl(repo, "/git/blobs/" + blobSha), null, token);
        if (((long?)json["size"] ?? 0) > RepoLayout.MaxItemBytes)
        {
            throw new GitHubApiException(GitHubFailure.Other, 200, "The file is too large.");
        }

        var content = ((string?)json["content"] ?? string.Empty).Replace("\n", string.Empty);
        return (string?)json["encoding"] == "base64" ? Convert.FromBase64String(content) : Encoding.UTF8.GetBytes(content);
    }

    /// <inheritdoc />
    public async Task<CommitOutcome> CommitAsync(RepoRef repo, string branch, IReadOnlyList<FileChange> changes, string message, CancellationToken token, RepoSnapshot? known = null)
    {
        // the single guard in front of every write: nothing outside bc2/ ever reaches the API
        foreach (var change in changes)
        {
            RepoLayout.GuardWritePath(change.Path);
        }

        for (var attempt = 1; attempt <= MaxCommitAttempts; attempt++)
        {
            // the caller's snapshot saves the read on the first attempt; the non-forced ref update below is the real guard
            var snapshot = (attempt == 1 ? known : null)
                           ?? await GetSnapshotAsync(repo, branch, token)
                           ?? throw new GitHubApiException(GitHubFailure.EmptyRepository, 409, "The repository is empty.");

            // compare only OUR files; foreign commits that moved the head are of no interest
            foreach (var change in changes.Where(c => c.CheckExpected))
            {
                var current = snapshot.Sha(change.Path);
                if (current != change.ExpectedSha)
                {
                    return new CommitOutcome(false, change.Path, current, snapshot);
                }
            }

            var entries = await BuildTreeEntriesAsync(repo, changes, snapshot, token);
            if (entries.Count == 0)
            {
                return new CommitOutcome(false, null, null, snapshot);
            }

            var tree = await SendAsync(HttpMethod.Post, RepoUrl(repo, "/git/trees"), new JObject { ["base_tree"] = snapshot.TreeSha, ["tree"] = entries }, token);
            var commit = await SendAsync(
                HttpMethod.Post,
                RepoUrl(repo, "/git/commits"),
                new JObject { ["message"] = Redactor.Redact(message), ["tree"] = (string)tree["sha"]!, ["parents"] = new JArray(snapshot.CommitSha) },
                token);
            var newCommit = (string)commit["sha"]!;

            try
            {
                // force:false is what makes "the head moved" an error instead of a lost commit
                await SendAsync(HttpMethod.Patch, RepoUrl(repo, "/git/refs/heads/" + EscapePath(branch)), new JObject { ["sha"] = newCommit, ["force"] = false }, token);
            }
            catch (GitHubApiException exception) when (exception.StatusCode == 422)
            {
                // somebody else committed in between: read the new head and try again
                _logger?.LogDebug("Branch moved during the commit (attempt {Attempt}), retrying", attempt);
                await Task.Delay(_retryDelay * attempt, token);
                continue;
            }

            // the new head is known exactly: our tree entries on top of the snapshot (no read needed)
            return new CommitOutcome(true, null, null, ApplyChanges(snapshot, changes, newCommit, (string)tree["sha"]!));
        }

        throw new GitHubApiException(GitHubFailure.HeadMoved, 422, "The branch kept changing; nothing was written.");
    }

    /// <inheritdoc />
    public async Task BootstrapEmptyAsync(RepoRef repo, string branch, CancellationToken token)
    {
        var body = new JObject
        {
            ["message"] = "BC2: create the bc2 folder",
            ["content"] = Convert.ToBase64String(new UTF8Encoding(false).GetBytes(RepoLayout.MarkerContent)),
            ["branch"] = branch,
        };

        await SendAsync(HttpMethod.Put, RepoUrl(repo, "/contents/" + RepoLayout.MarkerPath), body, token);
    }

    // The snapshot after a successful commit: the old files with our writes and deletes applied.
    private static RepoSnapshot ApplyChanges(RepoSnapshot before, IReadOnlyList<FileChange> changes, string commitSha, string treeSha)
    {
        var files = new Dictionary<string, string>(before.Files, StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change.NewSha is { } sha)
            {
                files[change.Path] = sha;
            }
            else
            {
                files.Remove(change.Path);
            }
        }

        return new RepoSnapshot(commitSha, treeSha, files);
    }

    // Builds the tree entries; deletes of files that are already gone and writes that change nothing are dropped
    // (deleting a missing path is a 422 at GitHub, and an identical write would only create an empty commit).
    // Text goes inline; binary content needs a blob of its own first (created before the tree, so a failure here leaves
    // the branch untouched; an unused blob is harmless).
    private async Task<JArray> BuildTreeEntriesAsync(RepoRef repo, IReadOnlyList<FileChange> changes, RepoSnapshot snapshot, CancellationToken token)
    {
        var entries = new JArray();
        foreach (var change in changes)
        {
            var current = snapshot.Sha(change.Path);
            if (change.IsDelete)
            {
                if (current is not null)
                {
                    entries.Add(new JObject { ["path"] = change.Path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = null });
                }
            }
            else if (current != change.NewSha)
            {
                var entry = new JObject { ["path"] = change.Path, ["mode"] = "100644", ["type"] = "blob" };
                if (change.Bytes is not null)
                {
                    var blob = await SendAsync(
                        HttpMethod.Post,
                        RepoUrl(repo, "/git/blobs"),
                        new JObject { ["content"] = Convert.ToBase64String(change.Bytes), ["encoding"] = "base64" },
                        token);
                    entry["sha"] = (string)blob["sha"]!;
                }
                else
                {
                    entry["content"] = change.Content;
                }

                entries.Add(entry);
            }
        }

        return entries;
    }

    private static string RepoUrl(RepoRef repo, string suffix)
        => $"repos/{Uri.EscapeDataString(repo.Owner)}/{Uri.EscapeDataString(repo.Name)}{suffix}";

    // Branch names may contain '/', which stays a separator in the URL path.
    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    // One request: headers, timeout, error mapping. Returns the parsed JSON body.
    private async Task<JObject> SendAsync(HttpMethod method, string url, JObject? body, CancellationToken token)
    {
        var secret = await _tokenProvider(token);
        try
        {
            return await SendOnceAsync(method, url, body, secret, token);
        }
        catch (GitHubApiException exception) when (exception.Failure == GitHubFailure.Unauthorized && _refreshAfterUnauthorized is not null)
        {
            // a GitHub App token may have been revoked or expired early: refresh once and repeat the call
            if (!await _refreshAfterUnauthorized(secret, token))
            {
                throw;
            }

            return await SendOnceAsync(method, url, body, await _tokenProvider(token), token);
        }
    }

    private async Task<JObject> SendOnceAsync(HttpMethod method, string url, JObject? body, string secret, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress, url));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.ParseAdd("BrickController2");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            _logger?.LogDebug("GitHub {Method} {Path} -> {Status}", method, url.Split('?')[0], (int)response.StatusCode);
            if (response.IsSuccessStatusCode)
            {
                return text.Length == 0 ? new JObject() : JObject.Parse(text);
            }

            throw MapError(response, text, secret);
        }
        catch (Exception exception) when (token.IsCancellationRequested && exception is HttpRequestException or System.IO.IOException)
        {
            // Android's handler reports a cancelled call as HttpRequestException("Canceled"), not as OperationCanceledException:
            // a cancel the caller asked for is a cancel, not "no connection"
            throw new OperationCanceledException(token);
        }
        catch (HttpRequestException exception)
        {
            throw new GitHubApiException(GitHubFailure.Offline, 0, Redactor.Redact(exception.Message, secret));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new GitHubApiException(GitHubFailure.Offline, 0, "Timeout");
        }
    }

    // Maps an error answer to a failure reason; the message is redacted.
    private static GitHubApiException MapError(HttpResponseMessage response, string body, string secret)
    {
        var status = (int)response.StatusCode;
        string detail;
        try
        {
            detail = (string?)JObject.Parse(body)["message"] ?? body;
        }
        catch (Exception)
        {
            detail = body;
        }

        detail = Redactor.Redact(detail, secret);
        var remaining = response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) ? values.FirstOrDefault() : null;
        var limited = status == 429 || (status == 403 && (remaining == "0" || detail.Contains("rate limit", StringComparison.OrdinalIgnoreCase)));
        if (limited)
        {
            DateTimeOffset? reset = response.Headers.TryGetValues("X-RateLimit-Reset", out var resets) && long.TryParse(resets.First(), out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
            return new GitHubApiException(GitHubFailure.RateLimited, status, detail, reset);
        }

        var failure = status switch
        {
            401 => GitHubFailure.Unauthorized,
            403 => GitHubFailure.Forbidden,
            404 => GitHubFailure.NotFound,
            409 when detail.Contains("empty", StringComparison.OrdinalIgnoreCase) => GitHubFailure.EmptyRepository,
            _ => GitHubFailure.Other,
        };
        return new GitHubApiException(failure, status, detail);
    }
}
