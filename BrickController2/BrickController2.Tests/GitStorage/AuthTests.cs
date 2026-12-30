// Tests of the device flow, the token provider (refresh rules) and the credential storage fallback.
#pragma warning disable xUnit1051 // in-memory tests
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sync;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Security;
using BrickController2.UI.Converters;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.GitStorage;

/// <summary>Clock that only moves when the test advances it.</summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FakeTimeProvider(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan span) => _now += span;
}

/// <summary>github.com/login/* with scripted JSON answers; records the form bodies.</summary>
public sealed class FakeAuthServer : HttpMessageHandler
{
    public Queue<(HttpStatusCode Status, string Json)> Answers { get; } = new();
    public List<(string Url, string Form)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
        var (status, json) = Answers.Dequeue();
        return new HttpResponseMessage(status) { Content = new StringContent(json) };
    }
}

public class DeviceFlowClientTests
{
    private readonly FakeAuthServer _server = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-29T10:00:00Z"));
    private readonly List<TimeSpan> _waits = new();

    private DeviceFlowClient NewClient() => new(new HttpClient(_server), "Iv.test", _time, (span, _) =>
    {
        _waits.Add(span);
        _time.Advance(span);
        return Task.CompletedTask;
    });

    private void Answer(string json) => _server.Answers.Enqueue((HttpStatusCode.OK, json));

    private const string CodeAnswer = "{\"device_code\":\"DEVCODE-SECRET\",\"user_code\":\"WDJB-MJHT\",\"verification_uri\":\"https://github.com/login/device\",\"expires_in\":900,\"interval\":5}";

    [Fact]
    public async Task Start_asks_for_a_code_with_only_the_client_id()
    {
        Answer(CodeAnswer);

        var code = await NewClient().StartAsync(default);

        code.UserCode.Should().Be("WDJB-MJHT");
        code.Interval.Should().Be(TimeSpan.FromSeconds(5));
        code.ExpiresAt.Should().Be(_time.GetUtcNow().AddSeconds(900));
        _server.Requests.Single().Url.Should().Be("https://github.com/login/device/code");
        _server.Requests.Single().Form.Should().Be("client_id=Iv.test");
        code.ToString().Should().NotContain("DEVCODE");
    }

    [Fact]
    public async Task Polling_waits_the_interval_handles_pending_and_slow_down_then_succeeds()
    {
        Answer(CodeAnswer);
        var client = NewClient();
        var code = await client.StartAsync(default);
        Answer("{\"error\":\"authorization_pending\"}");
        Answer("{\"error\":\"slow_down\"}");
        Answer("{\"error\":\"authorization_pending\"}");
        Answer("{\"access_token\":\"ghu_abcdefghijklmnop\",\"expires_in\":28800,\"refresh_token\":\"ghr_abcdefghijklmnop\",\"refresh_token_expires_in\":15811200}");

        var credentials = await client.PollAsync(code, default);

        _waits.Should().Equal(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        credentials.Kind.Should().Be(GitLoginKind.GitHubApp);
        credentials.AccessToken.Should().Be("ghu_abcdefghijklmnop");
        credentials.RefreshToken.Should().Be("ghr_abcdefghijklmnop");
        credentials.AccessExpiresAt.Should().Be(_time.GetUtcNow().AddSeconds(28800));
        _server.Requests.Last().Form.Should().Contain("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code").And.Contain("device_code=DEVCODE-SECRET");
    }

    [Fact]
    public async Task Slow_down_may_carry_the_new_interval()
    {
        Answer(CodeAnswer);
        var client = NewClient();
        var code = await client.StartAsync(default);
        Answer("{\"error\":\"slow_down\",\"interval\":15}");
        Answer("{\"access_token\":\"ghu_abcdefghijklmnop\"}");

        var credentials = await client.PollAsync(code, default);

        _waits.Should().Equal(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
        credentials.RefreshToken.Should().BeNull("an App without expiring tokens answers without a refresh token");
        credentials.AccessExpiresAt.Should().BeNull();
    }

    [Theory]
    [InlineData("expired_token", DeviceFlowFailure.Expired)]
    [InlineData("access_denied", DeviceFlowFailure.Denied)]
    [InlineData("device_flow_disabled", DeviceFlowFailure.DeviceFlowDisabled)]
    [InlineData("incorrect_client_credentials", DeviceFlowFailure.Configuration)]
    [InlineData("incorrect_device_code", DeviceFlowFailure.Configuration)]
    [InlineData("something_new", DeviceFlowFailure.Other)]
    public async Task Poll_errors_are_mapped(string error, DeviceFlowFailure expected)
    {
        Answer(CodeAnswer);
        var client = NewClient();
        var code = await client.StartAsync(default);
        Answer("{\"error\":\"" + error + "\"}");

        var act = () => client.PollAsync(code, default);

        (await act.Should().ThrowAsync<DeviceFlowException>()).Which.Failure.Should().Be(expected);
    }

    [Fact]
    public async Task Polling_stops_when_the_code_has_expired()
    {
        Answer("{\"device_code\":\"d\",\"user_code\":\"u\",\"expires_in\":10,\"interval\":5}");
        var client = NewClient();
        var code = await client.StartAsync(default);
        Answer("{\"error\":\"authorization_pending\"}");
        Answer("{\"error\":\"authorization_pending\"}");

        var act = () => client.PollAsync(code, default);

        (await act.Should().ThrowAsync<DeviceFlowException>()).Which.Failure.Should().Be(DeviceFlowFailure.Expired);
    }

    [Fact]
    public async Task Cancellation_stops_polling()
    {
        Answer(CodeAnswer);
        using var cts = new CancellationTokenSource();
        var client = new DeviceFlowClient(new HttpClient(_server), "Iv.test", _time, (_, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        var code = await client.StartAsync(default);

        var act = () => client.PollAsync(code, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _server.Requests.Should().HaveCount(1, "no poll was sent after the cancel");
    }

    [Fact]
    public async Task No_request_ever_contains_a_client_secret()
    {
        Answer(CodeAnswer);
        var client = NewClient();
        var code = await client.StartAsync(default);
        Answer("{\"access_token\":\"ghu_abcdefghijklmnop\",\"refresh_token\":\"ghr_abcdefghijklmnop\",\"expires_in\":1}");
        await client.PollAsync(code, default);
        Answer("{\"access_token\":\"ghu_zzzzzzzzzzzzzzzz\",\"refresh_token\":\"ghr_zzzzzzzzzzzzzzzz\",\"expires_in\":1}");
        await client.RefreshAsync("ghr_abcdefghijklmnop", default);

        _server.Requests.Should().OnlyContain(r => !r.Form.Contains("client_secret") && !r.Url.Contains("secret"));
        _server.Requests.Last().Form.Should().Contain("grant_type=refresh_token");
    }

    [Fact]
    public async Task Offline_and_garbage_answers_are_reported()
    {
        var offline = new DeviceFlowClient(new HttpClient(new ThrowingHandler()), "Iv.test");
        (await ((Func<Task>)(() => offline.StartAsync(default))).Should().ThrowAsync<DeviceFlowException>()).Which.Failure.Should().Be(DeviceFlowFailure.Offline);

        _server.Answers.Enqueue((HttpStatusCode.OK, "<html>"));
        (await ((Func<Task>)(() => NewClient().StartAsync(default))).Should().ThrowAsync<DeviceFlowException>()).Which.Failure.Should().Be(DeviceFlowFailure.Other);
    }

    [Fact]
    public async Task Poll_retries_after_a_network_timeout_and_garbage_until_the_token_comes()
    {
        var handler = new SequenceHandler(
            _ => throw new TaskCanceledException("the client's own timeout"),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>captive portal</html>") },
            _ => throw new HttpRequestException(),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"ghu_zzzzzzzzzzzzzzzz\"}") });
        var client = new DeviceFlowClient(new HttpClient(handler), "Iv.test", _time, (span, _) =>
        {
            _time.Advance(span);
            return Task.CompletedTask;
        });
        var code = new DeviceCodeInfo("DEV", "ABCD", "https://github.com/login/device", _time.GetUtcNow().AddMinutes(15), TimeSpan.FromSeconds(5));

        var credentials = await client.PollAsync(code, default);

        credentials.AccessToken.Should().Be("ghu_zzzzzzzzzzzzzzzz");
        handler.Calls.Should().Be(4);
    }

    [Fact]
    public async Task Poll_keeps_retrying_a_dead_network_until_the_code_expires()
    {
        var handler = new SequenceHandler(_ => throw new HttpRequestException());
        var client = new DeviceFlowClient(new HttpClient(handler), "Iv.test", _time, (span, _) =>
        {
            _time.Advance(span);
            return Task.CompletedTask;
        });
        var code = new DeviceCodeInfo("DEV", "ABCD", "https://github.com/login/device", _time.GetUtcNow().AddMinutes(1), TimeSpan.FromSeconds(5));

        var act = () => client.PollAsync(code, default);

        (await act.Should().ThrowAsync<DeviceFlowException>()).Which.Failure.Should().Be(DeviceFlowFailure.Expired);
        handler.Calls.Should().BeGreaterThan(5);
    }

    /// <summary>Answers each call with the next function; the last one repeats.</summary>
    private sealed class SequenceHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] steps) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var step = steps[Math.Min(Calls, steps.Length - 1)];
            Calls++;
            return Task.FromResult(step(request));
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException();
    }
}

public class GitTokenProviderTests
{
    private readonly FakeAuthServer _server = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-29T10:00:00Z"));
    private readonly FakeSecretStore _store = new();

    private GitTokenProvider NewProvider() => new(_store, new DeviceFlowClient(new HttpClient(_server), "Iv.test", _time), _time);

    private void Stored(DateTimeOffset? expires, string? refresh = "ghr_oldoldoldold") => _store.Value = new GitCredentials(GitLoginKind.GitHubApp, "ghu_oldoldoldold", refresh, expires);

    private void Answer(string json) => _server.Answers.Enqueue((HttpStatusCode.OK, json));

    private const string NewPair = "{\"access_token\":\"ghu_newnewnewnew\",\"refresh_token\":\"ghr_newnewnewnew\",\"expires_in\":28800,\"refresh_token_expires_in\":100000}";

    [Fact]
    public async Task Access_tokens_are_used_as_stored_without_any_refresh()
    {
        _store.Value = new GitCredentials(GitLoginKind.AccessToken, "github_pat_x");

        (await NewProvider().GetAccessTokenAsync(default)).Should().Be("github_pat_x");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_login_is_unauthorized()
    {
        var act = () => NewProvider().GetAccessTokenAsync(default);
        (await act.Should().ThrowAsync<GitHubApiException>()).Which.Failure.Should().Be(GitHubFailure.Unauthorized);
    }

    [Fact]
    public async Task A_valid_app_token_is_not_refreshed()
    {
        Stored(_time.GetUtcNow().AddHours(2));
        (await NewProvider().GetAccessTokenAsync(default)).Should().Be("ghu_oldoldoldold");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_token_close_to_expiry_is_refreshed_and_persisted_before_it_is_returned()
    {
        Stored(_time.GetUtcNow().AddMinutes(3));
        Answer(NewPair);

        var token = await NewProvider().GetAccessTokenAsync(default);

        token.Should().Be("ghu_newnewnewnew");
        _store.Value!.RefreshToken.Should().Be("ghr_newnewnewnew", "the refresh token is single use, the new pair must be stored");
        _server.Requests.Single().Form.Should().Contain("refresh_token=ghr_oldoldoldold");
    }

    [Fact]
    public async Task Concurrent_calls_refresh_only_once()
    {
        Stored(_time.GetUtcNow().AddMinutes(1));
        Answer(NewPair);
        var provider = NewProvider();

        var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => provider.GetAccessTokenAsync(default)));

        tokens.Should().OnlyContain(t => t == "ghu_newnewnewnew");
        _server.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_dead_refresh_token_signs_out()
    {
        Stored(_time.GetUtcNow().AddMinutes(1));
        Answer("{\"error\":\"bad_refresh_token\"}");

        var act = () => NewProvider().GetAccessTokenAsync(default);

        (await act.Should().ThrowAsync<GitHubApiException>()).Which.Failure.Should().Be(GitHubFailure.Unauthorized);
        _store.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_refresh_without_secret_that_GitHub_rejects_keeps_the_login()
    {
        Stored(_time.GetUtcNow().AddMinutes(1));
        Answer("{\"error\":\"incorrect_client_credentials\"}");

        var act = () => NewProvider().GetAccessTokenAsync(default);

        await act.Should().ThrowAsync<GitHubApiException>();
        _store.Value.Should().NotBeNull("the stored login stays so the user can see and fix the problem");
    }

    [Fact]
    public async Task Non_expiring_app_tokens_are_never_refreshed()
    {
        Stored(null, refresh: null);
        (await NewProvider().GetAccessTokenAsync(default)).Should().Be("ghu_oldoldoldold");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task After_a_401_the_token_is_refreshed_once_even_for_several_callers()
    {
        Stored(_time.GetUtcNow().AddHours(1));
        Answer(NewPair);
        var provider = NewProvider();

        (await provider.RefreshAfterUnauthorizedAsync("ghu_oldoldoldold", default)).Should().BeTrue();
        (await provider.RefreshAfterUnauthorizedAsync("ghu_oldoldoldold", default)).Should().BeTrue("a newer token is already stored, so the caller just repeats the call");
        _server.Requests.Should().HaveCount(1);
    }
}

public class CredentialStorageTests
{
    [Fact]
    public async Task Without_SecureStorage_the_bundle_falls_back_to_the_preferences_and_says_so()
    {
        var preferences = new FakePreferences();
        var store = new MauiGitSecretStore(preferences);

        await store.SaveAsync(new GitCredentials(GitLoginKind.AccessToken, "github_pat_ABCDEFGH"));

        // SecureStorage is not available on the test host
        store.IsEncrypted.Should().BeFalse();
        (await store.LoadAsync())!.AccessToken.Should().Be("github_pat_ABCDEFGH");
        await store.ClearAsync();
        (await store.LoadAsync()).Should().BeNull();
        preferences.AllValues.Should().OnlyContain(v => !v.Contains("github_pat"));
    }

    [Fact]
    public void Credentials_never_print_their_token()
        => new GitCredentials(GitLoginKind.AccessToken, "github_pat_ABCDEFGH").ToString().Should().NotContain("github_pat");
}

public class CoreSeamTests
{
    [Fact]
    public async Task The_default_sync_service_is_inactive_and_does_nothing()
    {
        IItemSyncService service = new NullItemSyncService();
        service.IsActive.Should().BeFalse();
        service.GetBadge(new Creation { Name = "x" }).Should().BeEmpty();
        (await service.ListRepositoryAsync(default)).Creations.Should().BeEmpty();
        await service.RunPrimaryActionAsync(new Creation { Name = "x" }, default);
    }

    [Fact]
    public void The_badge_converter_returns_text_or_visibility_and_hides_inactive_services()
    {
        var converter = new ItemSyncBadgeConverter();
        var item = new Creation { Name = "x" };
        var inactive = new NullItemSyncService();

        converter.Convert(new object?[] { item, inactive, 0 }, typeof(string), null, null!).Should().Be(string.Empty);
        converter.Convert(new object?[] { item, inactive, 0 }, typeof(bool), "visible", null!).Should().Be(false);
        converter.Convert(new object?[] { null, null, 0 }, typeof(string), null, null!).Should().Be(string.Empty);

        var rig = new GitStorageRig();
        converter.Convert(new object?[] { item, rig.Service, 0 }, typeof(bool), "visible", null!).Should().Be(false, "no repository state read yet");
    }
}

public class CachingGitSecretStoreTests
{
    // Counts the reads of the real store.
    private sealed class CountingStore : IGitSecretStore
    {
        public int Loads { get; private set; }
        public GitCredentials? Value { get; set; }
        public bool IsEncrypted => true;
        public Task<GitCredentials?> LoadAsync() { Loads++; return Task.FromResult(Value); }
        public Task SaveAsync(GitCredentials credentials) { Value = credentials; return Task.CompletedTask; }
        public Task ClearAsync() { Value = null; return Task.CompletedTask; }
    }

    private static GitCredentials Token(string value) => new(GitLoginKind.AccessToken, value);

    [Fact]
    public async Task The_real_store_is_read_once_however_many_requests_ask_for_the_token()
    {
        var inner = new CountingStore { Value = Token("a") };
        var provider = new GitTokenProvider(new CachingGitSecretStore(inner));

        for (var i = 0; i < 14; i++)
        {
            (await provider.GetAccessTokenAsync(default)).Should().Be("a");
        }

        inner.Loads.Should().Be(1);
    }

    [Fact]
    public async Task Save_and_clear_replace_the_copy()
    {
        var inner = new CountingStore { Value = Token("a") };
        var store = new CachingGitSecretStore(inner);
        (await store.LoadAsync())!.AccessToken.Should().Be("a");

        await store.SaveAsync(Token("b"));
        (await store.LoadAsync())!.AccessToken.Should().Be("b");

        await store.ClearAsync();
        (await store.LoadAsync()).Should().BeNull();
        inner.Loads.Should().Be(1, "after the first read only the cache answers");
    }

    [Fact]
    public async Task A_refreshed_token_is_what_the_next_request_sends()
    {
        var inner = new CountingStore { Value = Token("old") };
        var store = new CachingGitSecretStore(inner);
        await store.LoadAsync();

        await store.SaveAsync(Token("new"));

        (await new GitTokenProvider(store).GetAccessTokenAsync(default)).Should().Be("new");
    }
}
