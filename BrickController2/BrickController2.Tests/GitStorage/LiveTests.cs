// Manual integration tests against real GitHub. They are SKIPPED unless the environment variables below are set, so the
// normal test run never touches the network. No token is ever written to a file or printed; only non-secret findings are.
//
//   Sign-in (device flow) + refresh-without-secret probe, interactive:
//     BC2_GIT_LIVE_SIGNIN=1 BC2_GIT_LIVE_OUT=/tmp/signin.txt dotnet test BrickController2.Tests --filter "FullyQualifiedName~LiveDeviceFlow"
//     -> the user code and URL appear in the file (and in the test output) within seconds; enter the code on github.com
//        within 15 minutes; the test then reports what the refresh and a repository call did.
//   Repository flow with a token (uses a scratch branch of the repository and deletes it again):
//     BC2_GIT_LIVE_TOKEN=$(gh auth token) BC2_GIT_LIVE_REPO=owner/name dotnet test BrickController2.Tests --filter "FullyQualifiedName~LiveRepository"
#pragma warning disable xUnit1051 // live tests use their own timeouts
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.GitStorage;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Security;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BrickController2.Tests.GitStorage;

public class LiveDeviceFlowTests
{
    private readonly ITestOutputHelper _output;

    public LiveDeviceFlowTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Sign_in_with_the_real_GitHub_App_and_probe_the_refresh()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BC2_GIT_LIVE_SIGNIN") == "1", "manual test: set BC2_GIT_LIVE_SIGNIN=1");
        var outFile = Environment.GetEnvironmentVariable("BC2_GIT_LIVE_OUT");
        void Say(string line)
        {
            _output.WriteLine(line);
            if (outFile is not null)
            {
                File.AppendAllText(outFile, line + "\n");
            }
        }

        var flow = new DeviceFlowClient(GitHubHttp.Create(), GitHubAppDefaults.ClientId);
        var code = await flow.StartAsync(default);
        Say($"USER CODE: {code.UserCode}");
        Say($"OPEN: {code.VerificationUri}");
        Say($"EXPIRES: {code.ExpiresAt:u}  poll interval {code.Interval.TotalSeconds:0}s");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var credentials = await flow.PollAsync(code, timeout.Token);
        Say("SIGNED IN: yes");
        Say($"access token expires: {(credentials.AccessExpiresAt is { } e ? e.ToString("u") : "never (non-expiring tokens)")}");
        Say($"refresh token present: {credentials.RefreshToken is not null}");

        if (credentials.RefreshToken is not null)
        {
            try
            {
                var renewed = await flow.RefreshAsync(credentials.RefreshToken, default);
                Say("REFRESH WITHOUT CLIENT SECRET: works (new pair received)");
                credentials = renewed;
            }
            catch (DeviceFlowException exception)
            {
                Say($"REFRESH WITHOUT CLIENT SECRET: failed with '{exception.Message}' ({exception.Failure})");
            }
        }

        var repoName = Environment.GetEnvironmentVariable("BC2_GIT_LIVE_REPO") ?? "J0EK3R/bc2-git-storage-test";
        RepoRef.TryParse(repoName, out var repo).Should().BeTrue();
        var client = new GitHubClient(GitHubHttp.Create(), _ => Task.FromResult(credentials.AccessToken));
        try
        {
            var info = await client.GetRepositoryAsync(repo, default);
            Say($"REPOSITORY CALL: ok, default branch {info.DefaultBranch}, private {info.IsPrivate}, push permission {(info.CanPush?.ToString() ?? "not reported")}");
            var snapshot = await client.GetSnapshotAsync(repo, info.DefaultBranch, default);
            Say($"SNAPSHOT: ok, {snapshot?.Files.Count ?? 0} files below bc2/");
        }
        catch (GitHubApiException exception)
        {
            Say($"REPOSITORY CALL: failed {exception.Failure} {exception.StatusCode} {Redactor.Redact(exception.Message)}");
        }
    }
}

public class LiveRepositoryTests
{
    private readonly ITestOutputHelper _output;

    public LiveRepositoryTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Upload_update_delete_on_a_scratch_branch_keep_foreign_files_untouched()
    {
        var token = Environment.GetEnvironmentVariable("BC2_GIT_LIVE_TOKEN");
        Assert.SkipUnless(!string.IsNullOrEmpty(token), "manual test: set BC2_GIT_LIVE_TOKEN and BC2_GIT_LIVE_REPO");
        RepoRef.TryParse(Environment.GetEnvironmentVariable("BC2_GIT_LIVE_REPO"), out var repo).Should().BeTrue();

        var client = new GitHubClient(GitHubHttp.Create(), _ => Task.FromResult(token!));
        var info = await client.GetRepositoryAsync(repo, default);
        var main = await client.GetSnapshotAsync(repo, info.DefaultBranch, default);
        main.Should().NotBeNull();

        // a scratch branch from the default head, removed at the end (the default branch is never written)
        var branch = "bc2-live-" + Guid.NewGuid().ToString("N")[..8];
        using var http = GitHubHttp.Create();
        async Task Api(HttpMethod method, string path, JObject? body)
        {
            using var request = new HttpRequestMessage(method, new Uri(GitHubClient.BaseAddress, $"repos/{repo.Owner}/{repo.Name}{path}"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("BrickController2");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (body is not null)
            {
                request.Content = new StringContent(body.ToString(), System.Text.Encoding.UTF8, "application/json");
            }

            (await http.SendAsync(request)).EnsureSuccessStatusCode();
        }

        await Api(HttpMethod.Post, "/git/refs", new JObject { ["ref"] = "refs/heads/" + branch, ["sha"] = main!.CommitSha });
        try
        {
            var path = RepoLayout.PathFor(ItemKind.Creation, "Live Truck");
            var first = await client.CommitAsync(repo, branch, new[] { FileChange.Write(path, "{\n  \"a\": 1\n}\n", null), FileChange.Overwrite(RepoLayout.MarkerPath, RepoLayout.MarkerContent) }, "BC2: add creation \"Live Truck\"", default);
            first.Committed.Should().BeTrue();
            first.Snapshot.Files.Should().ContainKey(path);

            var staleSha = first.Snapshot.Sha(path);
            var second = await client.CommitAsync(repo, branch, new[] { FileChange.Write(path, "{\n  \"a\": 2\n}\n", staleSha) }, "BC2: update creation \"Live Truck\"", default);
            second.Committed.Should().BeTrue();

            var conflict = await client.CommitAsync(repo, branch, new[] { FileChange.Write(path, "x\n", staleSha) }, "m", default);
            conflict.IsConflict.Should().BeTrue("the file changed since the stale hash");

            var removed = await client.CommitAsync(repo, branch, new[] { FileChange.Delete(path, second.Snapshot.Sha(path)!), FileChange.Delete(RepoLayout.MarkerPath, second.Snapshot.Sha(RepoLayout.MarkerPath)!) }, "BC2: delete creation \"Live Truck\"", default);
            removed.Committed.Should().BeTrue();
            removed.Snapshot.Files.Keys.Should().BeEquivalentTo(main.Files.Keys, "only our own files were added and removed again");
            _output.WriteLine("live repository flow ok on scratch branch " + branch);
        }
        finally
        {
            await Api(HttpMethod.Delete, "/git/refs/heads/" + branch, null);
        }
    }
}
