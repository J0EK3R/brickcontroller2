// Tests of the GitHub client against the in-memory fake: layout guard, foreign files, moved head, errors.
#pragma warning disable xUnit1051 // the fake server answers synchronously, test cancellation tokens add nothing
using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Serialization;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BrickController2.Tests.GitStorage;

public class GitHubClientTests
{
    private static readonly RepoRef Repo = new("o", "r");
    private readonly FakeGitHubServer _server = new();

    private GitHubClient NewClient(string token = FakeGitHubServer.Token)
        => new(new HttpClient(_server) { BaseAddress = GitHubClient.BaseAddress }, _ => Task.FromResult(token), retryDelay: TimeSpan.Zero);

    private void SeedForeign() => _server.Seed(("README.md", "readme\n"), ("espblocks/sample/project.json", "{}\n"));

    [Fact]
    public async Task A_cancel_that_the_handler_reports_as_a_failed_request_is_a_cancel_not_offline()
    {
        // Android reports a cancelled call as HttpRequestException("Canceled")
        using var source = new CancellationTokenSource();
        var client = new GitHubClient(
            new HttpClient(new CancelThenFailHandler(source)) { BaseAddress = GitHubClient.BaseAddress },
            _ => Task.FromResult(FakeGitHubServer.Token),
            retryDelay: TimeSpan.Zero);

        var act = () => client.GetRepositoryAsync(Repo, source.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class CancelThenFailHandler(CancellationTokenSource source) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            source.Cancel();
            throw new HttpRequestException("Canceled");
        }
    }

    [Fact]
    public async Task Repository_info_reports_branch_visibility_and_permission()
    {
        _server.IsPrivate = false;
        var info = await NewClient().GetRepositoryAsync(Repo, default);
        info.Should().Be(new RepoInfo("main", false, false, true));
    }

    [Fact]
    public async Task Snapshot_lists_only_the_bc2_folder_and_reads_two_trees()
    {
        SeedForeign();
        _server.ForeignCommit("bc2/creations/a.bc2c.json", "A\n");

        var snapshot = await NewClient().GetSnapshotAsync(Repo, "main", default);

        snapshot!.Files.Keys.Should().BeEquivalentTo(new[] { "bc2/creations/a.bc2c.json" });
        _server.Requests.Select(r => r.Path).Should().NotContain(p => p.Contains("espblocks"));
    }

    [Fact]
    public async Task Empty_repository_gives_no_snapshot_and_bootstrap_creates_the_marker()
    {
        var client = NewClient();
        (await client.GetSnapshotAsync(Repo, "main", default)).Should().BeNull();

        await client.BootstrapEmptyAsync(Repo, "main", default);

        _server.TextOf(RepoLayout.MarkerPath).Should().Be(RepoLayout.MarkerContent);
        (await client.GetSnapshotAsync(Repo, "main", default))!.Files.Should().ContainKey(RepoLayout.MarkerPath);
    }

    [Fact]
    public async Task Commit_adds_a_file_and_leaves_foreign_files_untouched()
    {
        SeedForeign();
        var before = _server.Files.ToDictionary(f => f.Key, f => f.Value);

        var outcome = await NewClient().CommitAsync(Repo, "main", new[] { FileChange.Write("bc2/creations/x.bc2c.json", "X\n", null) }, "BC2: add creation \"X\"", default);

        outcome.Committed.Should().BeTrue();
        _server.TextOf("bc2/creations/x.bc2c.json").Should().Be("X\n");
        foreach (var (path, sha) in before)
        {
            _server.ShaOf(path).Should().Be(sha, path);
        }

        _server.Commits.Should().Be(2);
    }

    [Fact]
    public async Task Commit_never_forces_the_ref_update()
    {
        SeedForeign();
        await NewClient().CommitAsync(Repo, "main", new[] { FileChange.Write("bc2/a.bc2c.json", "A\n", null) }, "m", default);

        _server.PatchBodies.Should().NotBeEmpty();
        _server.PatchBodies.Select(b => (bool)JObject.Parse(b)["force"]!).Should().OnlyContain(f => f == false);
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("espblocks/x")]
    [InlineData("bc2/../x")]
    [InlineData("bc2/")]
    [InlineData("bc2")]
    public async Task Paths_outside_bc2_are_refused_before_any_request(string path)
    {
        SeedForeign();
        var act = () => NewClient().CommitAsync(Repo, "main", new[] { FileChange.Overwrite(path, "x") }, "m", default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Head_moved_by_a_foreign_path_is_followed_silently_with_one_retry()
    {
        SeedForeign();
        _server.BeforeRefPatch = () => _server.ForeignCommit("espblocks/other.txt", "x\n");

        var outcome = await NewClient().CommitAsync(Repo, "main", new[] { FileChange.Write("bc2/creations/x.bc2c.json", "X\n", null) }, "m", default);

        outcome.Committed.Should().BeTrue();
        _server.TextOf("bc2/creations/x.bc2c.json").Should().Be("X\n");
        _server.TextOf("espblocks/other.txt").Should().Be("x\n", "the foreign commit survives");
        _server.PatchBodies.Should().HaveCount(2, "the first update was rejected with 422, the second succeeded");
    }

    [Fact]
    public async Task Head_moved_in_our_file_gives_a_conflict_and_no_commit()
    {
        SeedForeign();
        _server.ForeignCommit("bc2/creations/x.bc2c.json", "old\n");
        var oldSha = _server.ShaOf("bc2/creations/x.bc2c.json");
        _server.BeforeRefPatch = () => _server.ForeignCommit("bc2/creations/x.bc2c.json", "someone else\n");
        var commitsBefore = _server.Commits;

        var outcome = await NewClient().CommitAsync(Repo, "main", new[] { FileChange.Write("bc2/creations/x.bc2c.json", "mine\n", oldSha) }, "m", default);

        outcome.IsConflict.Should().BeTrue();
        outcome.ConflictPath.Should().Be("bc2/creations/x.bc2c.json");
        _server.TextOf("bc2/creations/x.bc2c.json").Should().Be("someone else\n");
        _server.Commits.Should().Be(commitsBefore + 2, "our abandoned commit objects exist but the branch was not moved by us");
    }

    [Fact]
    public async Task Delete_removes_the_file_and_deleting_a_missing_file_is_a_no_op()
    {
        SeedForeign();
        _server.ForeignCommit("bc2/creations/x.bc2c.json", "X\n");
        var client = NewClient();
        var sha = _server.ShaOf("bc2/creations/x.bc2c.json")!;

        (await client.CommitAsync(Repo, "main", new[] { FileChange.Delete("bc2/creations/x.bc2c.json", sha) }, "m", default)).Committed.Should().BeTrue();
        _server.ShaOf("bc2/creations/x.bc2c.json").Should().BeNull();

        (await client.CommitAsync(Repo, "main", new[] { FileChange.DeleteAny("bc2/creations/x.bc2c.json") }, "m", default)).Committed.Should().BeFalse();
        _server.ShaOf("README.md").Should().NotBeNull();
    }

    [Fact]
    public async Task Writing_identical_content_creates_no_commit()
    {
        SeedForeign();
        var client = NewClient();
        await client.CommitAsync(Repo, "main", new[] { FileChange.Write("bc2/a.bc2c.json", "A\n", null) }, "m", default);
        var commits = _server.Commits;

        var outcome = await client.CommitAsync(Repo, "main", new[] { FileChange.Overwrite("bc2/a.bc2c.json", "A\n") }, "m", default);

        outcome.Committed.Should().BeFalse();
        _server.Commits.Should().Be(commits);
    }

    [Theory]
    [InlineData(401, GitHubFailure.Unauthorized)]
    [InlineData(403, GitHubFailure.Forbidden)]
    [InlineData(404, GitHubFailure.NotFound)]
    [InlineData(500, GitHubFailure.Other)]
    public async Task Http_errors_are_mapped(int status, GitHubFailure expected)
    {
        _server.FailWithStatus = status;
        var act = () => NewClient().GetRepositoryAsync(Repo, default);
        (await act.Should().ThrowAsync<GitHubApiException>()).Which.Failure.Should().Be(expected);
    }

    [Fact]
    public async Task Rate_limit_and_offline_are_recognized()
    {
        _server.FailWithStatus = 429;
        (await ((Func<Task>)(() => NewClient().GetRepositoryAsync(Repo, default))).Should().ThrowAsync<GitHubApiException>()).Which.Failure.Should().Be(GitHubFailure.RateLimited);

        _server.FailWithStatus = null;
        _server.Offline = true;
        (await ((Func<Task>)(() => NewClient().GetRepositoryAsync(Repo, default))).Should().ThrowAsync<GitHubApiException>()).Which.Failure.Should().Be(GitHubFailure.Offline);
    }

    [Fact]
    public async Task Error_messages_never_contain_the_token()
    {
        _server.FailWithStatus = 500;
        _server.FailMessage = "boom " + FakeGitHubServer.Token;

        var act = () => NewClient().GetRepositoryAsync(Repo, default);

        (await act.Should().ThrowAsync<GitHubApiException>()).Which.Message.Should().NotContain("TESTTOKEN").And.Contain("***");
    }

    [Fact]
    public async Task Wrong_token_is_unauthorized_and_the_token_goes_only_in_the_header()
    {
        var act = () => NewClient("github_pat_WRONGTOKEN987654321").GetRepositoryAsync(Repo, default);

        (await act.Should().ThrowAsync<GitHubApiException>()).Which.Failure.Should().Be(GitHubFailure.Unauthorized);
        _server.Requests.Should().OnlyContain(r => !(r.Path + r.Body).Contains("WRONGTOKEN"));
    }

    [Fact]
    public async Task Unauthorized_triggers_one_refresh_and_a_repeat()
    {
        var token = "github_pat_STALESTALESTALE0000";
        var refreshes = 0;
        var client = new GitHubClient(
            new HttpClient(_server) { BaseAddress = GitHubClient.BaseAddress },
            _ => Task.FromResult(token),
            retryDelay: TimeSpan.Zero,
            refreshAfterUnauthorized: (_, _) =>
            {
                refreshes++;
                token = FakeGitHubServer.Token;
                return Task.FromResult(true);
            });

        (await client.GetRepositoryAsync(Repo, default)).DefaultBranch.Should().Be("main");

        refreshes.Should().Be(1);
    }

    [Fact]
    public async Task Cancellation_is_not_reported_as_offline()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var act = () => NewClient().GetRepositoryAsync(Repo, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Blob_hash_matches_git()
    {
        // verified with `git hash-object`: printf 'hello\n' | git hash-object --stdin
        ItemSerializer.BlobSha("hello\n").Should().Be("ce013625030ba8dba906f756967f9e9ca394464a");
        ItemSerializer.BlobSha(string.Empty).Should().Be("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391");
    }
}
