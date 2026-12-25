// Host tests: starts the real host (simulation) in-process on a free port and checks login, guard and healthz.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Host;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// A running in-process host with an HTTP client that does not follow redirects or keep cookies by itself.
/// </summary>
public sealed class RunningHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task<int> _run;
    private readonly TempDir _dir = new();
    private readonly string? _oldXdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");

    private RunningHost(int port, bool requireToken, string? settingsJson)
    {
        if (settingsJson is not null)
        {
            File.WriteAllText(System.IO.Path.Combine(_dir.Path, "settings.json"), settingsJson);
        }

        Port = port;
        Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
        };
        string[] args = ["--simulate", "--data-dir", _dir.Path, "--url", $"http://127.0.0.1:{port}"];
        _run = HostRunner.RunAsync(requireToken ? [.. args, "--require-token"] : args, TextWriter.Null, TextWriter.Null, _stop.Token);
    }

    /// <summary>
    /// Port the host listens on.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// Client for requests.
    /// </summary>
    public HttpClient Client { get; }

    /// <summary>
    /// Data folder of the host.
    /// </summary>
    public string DataDir => _dir.Path;

    /// <summary>
    /// Starts a host and waits until /healthz answers.
    /// </summary>
    /// <param name="requireToken">True (default) starts with the login on, false with the default (off).</param>
    /// <param name="settingsJson">Optional content of settings.json written before the start.</param>
    public static async Task<RunningHost> StartAsync(bool requireToken = true, string? settingsJson = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var host = new RunningHost(port, requireToken, settingsJson);
        var up = await Wait.UntilAsync(() => host._run.IsCompleted || host.IsHealthy(), 20000);
        if (host._run.IsCompleted)
        {
            await host._run; // surfaces the exception that stopped the host
        }

        up.Should().BeTrue("the host must start");
        return host;
    }

    /// <summary>
    /// The token the host created.
    /// </summary>
    public string Token => File.ReadAllText(Path.Combine(DataDir, "token")).Trim();

    /// <summary>
    /// Logs in and returns the cookie header value.
    /// </summary>
    public async Task<string> LoginAsync(string? token = null)
    {
        var response = await Client.PostAsync("/login", new FormUrlEncodedContent([new("token", token ?? Token)]));
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var setCookie = response.Headers.GetValues("Set-Cookie").Single();
        return setCookie.Split(';')[0];
    }

    /// <summary>
    /// GET with a cookie.
    /// </summary>
    public Task<HttpResponseMessage> GetAsync(string path, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return Client.SendAsync(request);
    }

    private bool IsHealthy()
    {
        try
        {
            return Client.GetAsync("/healthz").GetAwaiter().GetResult().IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _run;
        Client.Dispose();
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _oldXdg);
        // the host sets the process default UI culture (explicit language choice); do not leak it into other tests
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = null;
        _dir.Dispose();
    }
}

[Collection("process-environment")]
public class HostEndpointTests
{
    [Fact]
    public async Task HealthzIsOpen()
    {
        await using var host = await RunningHost.StartAsync();

        var response = await host.GetAsync("/healthz");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"status\":\"ok\"");
    }

    [Fact]
    public async Task UnauthenticatedPagesRedirectToLoginAndOtherRequestsAre401()
    {
        await using var host = await RunningHost.StartAsync();

        var page = await host.GetAsync("/devices");
        page.StatusCode.Should().Be(HttpStatusCode.Redirect);
        page.Headers.Location!.ToString().Should().Be("/login");

        (await host.GetAsync("/_blazor/negotiate")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetAsync("/_framework/blazor.web.js")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WrongTokenIsRejectedAndRightTokenGivesAWorkingCookie()
    {
        await using var host = await RunningHost.StartAsync();

        var bad = await host.Client.PostAsync("/login", new FormUrlEncodedContent([new("token", "nope")]));
        bad.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        bad.Headers.Contains("Set-Cookie").Should().BeFalse();

        var cookie = await host.LoginAsync();
        var home = await host.GetAsync("/devices", cookie);
        home.StatusCode.Should().Be(HttpStatusCode.OK);
        (await home.Content.ReadAsStringAsync()).Should().Contain("blazor.web.js");
        (await host.GetAsync("/_framework/blazor.web.js", cookie)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task FiveWrongTokensThrottleTheClient()
    {
        await using var host = await RunningHost.StartAsync();

        for (var i = 0; i < 5; i++)
        {
            await host.Client.PostAsync("/login", new FormUrlEncodedContent([new("token", "x")]));
        }

        var throttled = await host.Client.PostAsync("/login", new FormUrlEncodedContent([new("token", host.Token)]));
        throttled.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task RegeneratingTheTokenLogsOutOldCookies()
    {
        await using var host = await RunningHost.StartAsync();
        var oldCookie = await host.LoginAsync();
        var oldToken = host.Token;

        // without an Origin header the request is refused
        var refused = await Post(host, "/settings/token/regenerate", oldCookie, withOrigin: false);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var ok = await Post(host, "/settings/token/regenerate", oldCookie, withOrigin: true);
        ok.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var newCookie = ok.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        host.Token.Should().NotBe(oldToken);
        (await host.GetAsync("/devices", oldCookie)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await host.GetAsync("/devices", newCookie)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LogoutNeedsPostAndClearsTheCookie()
    {
        await using var host = await RunningHost.StartAsync();
        var cookie = await host.LoginAsync();

        var response = await Post(host, "/logout", cookie, withOrigin: true);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.GetValues("Set-Cookie").Single().Should().Contain("expires=");
    }

    [Fact]
    public async Task DataFolderHoldsTheFilesTheHostCreates()
    {
        await using var host = await RunningHost.StartAsync();

        Directory.GetFiles(host.DataDir).Select(Path.GetFileName).Should().Contain(["token", "creations.db3", "devices.db3"]);
    }

    [Fact]
    public async Task NoAuthWithAPublicUrlIsRefused()
    {
        var err = new StringWriter();

        var code = await HostRunner.RunAsync(["--no-auth", "--url", "http://0.0.0.0:1"], TextWriter.Null, err);

        code.Should().Be(2);
        err.ToString().Should().Contain("loopback");
    }

    [Fact]
    public async Task ShowTokenAndRegenerateVerbsPrintAndExit()
    {
        using var dir = new TempDir();
        var shown = new StringWriter();
        (await HostRunner.RunAsync(["--data-dir", dir.Path, "--show-token"], shown, TextWriter.Null)).Should().Be(0);
        var token = shown.ToString().Trim();
        token.Should().NotBeEmpty();

        var regenerated = new StringWriter();
        (await HostRunner.RunAsync(["--data-dir", dir.Path, "--regenerate-token"], regenerated, TextWriter.Null)).Should().Be(0);
        regenerated.ToString().Trim().Should().NotBe(token);
    }

    [Fact]
    public async Task DefaultHostNeedsNoLoginButStillChecksTheOrigin()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);

        var page = await host.GetAsync("/devices");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetAsync("/_framework/blazor.web.js")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetAsync("/login")).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // a foreign Origin is still refused on the circuit and on the state changing posts
        var foreign = new HttpRequestMessage(HttpMethod.Get, "/_blazor/negotiate");
        foreign.Headers.Add("Origin", "http://evil.example");
        (await host.Client.SendAsync(foreign)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Post(host, "/settings/access", null, withOrigin: false, "required=true")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await host.GetAsync("/devices")).StatusCode.Should().Be(HttpStatusCode.OK, "the refused post changed nothing");
    }

    [Fact]
    public async Task SwitchingOnKeepsTheCurrentBrowserLoggedInAndPersists()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);

        var on = await Post(host, "/settings/access", null, withOrigin: true, "required=true");

        on.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var cookie = on.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        (await host.GetAsync("/devices", cookie)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetAsync("/devices")).StatusCode.Should().Be(HttpStatusCode.Redirect, "a fresh browser must log in now");
        File.ReadAllText(Path.Combine(host.DataDir, "settings.json")).Should().Contain("\"RequireToken\": true");

        var off = await Post(host, "/settings/access", cookie, withOrigin: true, "required=false");

        off.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await host.GetAsync("/devices")).StatusCode.Should().Be(HttpStatusCode.OK);
        File.ReadAllText(Path.Combine(host.DataDir, "settings.json")).Should().Contain("\"RequireToken\": false");
    }

    [Fact]
    public async Task SwitchingOffNeedsASessionWhileTheLoginIsRequired()
    {
        await using var host = await RunningHost.StartAsync();

        var anonymous = await Post(host, "/settings/access", null, withOrigin: true, "required=false");

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetAsync("/devices")).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    /// <summary>
    /// True when the response carries either anti-embedding header.
    /// </summary>
    private static bool HasEmbeddingHeaders(HttpResponseMessage r) =>
        r.Headers.Contains("X-Frame-Options")
        || (r.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.Any(v => v.Contains("frame-ancestors", StringComparison.Ordinal)));

    [Fact]
    public async Task EmbeddingIsAllowedByDefaultAndNoResponseCarriesFrameHeaders()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);

        foreach (var path in new[] { "/", "/devices", "/settings/web-access", "/healthz", "/_framework/blazor.web.js", "/login" })
        {
            HasEmbeddingHeaders(await host.GetAsync(path)).Should().BeFalse($"{path} must be embeddable while the option is off");
        }
    }

    [Fact]
    public async Task SettingsFileBlockEmbeddingSetsTheHeadersOnPagesAndLoginPage()
    {
        await using var host = await RunningHost.StartAsync(settingsJson: """{ "web": { "blockEmbedding": true } }""");

        var login = await host.GetAsync("/login");
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        login.Headers.GetValues("X-Frame-Options").Should().Equal("SAMEORIGIN");
        login.Headers.GetValues("Content-Security-Policy").Should().Equal("frame-ancestors 'self'");

        var cookie = await host.LoginAsync();
        foreach (var path in new[] { "/", "/devices", "/_framework/blazor.web.js", "/healthz" })
        {
            var page = await host.GetAsync(path, cookie);
            page.Headers.GetValues("X-Frame-Options").Should().Equal(new[] { "SAMEORIGIN" }, path);
            page.Headers.GetValues("Content-Security-Policy").Should().Equal(new[] { "frame-ancestors 'self'" }, path);
        }
    }

    [Fact]
    public async Task EmbeddingSwitchWorksAtRunTimeAndPersists()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);

        var on = await Post(host, "/settings/embedding", null, withOrigin: true, "block=true");

        on.StatusCode.Should().Be(HttpStatusCode.Redirect);
        HasEmbeddingHeaders(await host.GetAsync("/devices")).Should().BeTrue();
        File.ReadAllText(Path.Combine(host.DataDir, "settings.json")).Should().Contain("\"BlockEmbedding\": true");

        var off = await Post(host, "/settings/embedding", null, withOrigin: true, "block=false");

        off.StatusCode.Should().Be(HttpStatusCode.Redirect);
        HasEmbeddingHeaders(await host.GetAsync("/devices")).Should().BeFalse();
        File.ReadAllText(Path.Combine(host.DataDir, "settings.json")).Should().Contain("\"BlockEmbedding\": false");
    }

    [Fact]
    public async Task EmbeddingSwitchRefusesForeignOrMissingOriginAndNeedsASession()
    {
        await using var host = await RunningHost.StartAsync();
        var cookie = await host.LoginAsync();

        (await Post(host, "/settings/embedding", cookie, withOrigin: false, "block=true")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var foreign = new HttpRequestMessage(HttpMethod.Post, "/settings/embedding")
        {
            Content = new StringContent("block=true", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        foreign.Headers.Add("Cookie", cookie);
        foreign.Headers.Add("Origin", "http://evil.example");
        (await host.Client.SendAsync(foreign)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Post(host, "/settings/embedding", null, withOrigin: true, "block=true")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        HasEmbeddingHeaders(await host.GetAsync("/devices", cookie)).Should().BeFalse("the refused posts changed nothing");
    }

    [Fact]
    public async Task SettingsFileRequireTokenStartsTheHostWithTheLogin()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "settings.json"), """{ "web": { "requireToken": true } }""");
        var port = FreePort();
        using var stop = new CancellationTokenSource();
        var run = HostRunner.RunAsync(["--simulate", "--data-dir", dir.Path, "--url", $"http://127.0.0.1:{port}"], TextWriter.Null, TextWriter.Null, stop.Token);
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        HttpStatusCode? status = null;
        await Wait.UntilAsync(() =>
        {
            try { status = client.GetAsync("/devices").GetAwaiter().GetResult().StatusCode; return true; }
            catch (HttpRequestException) { return run.IsCompleted; }
        }, 20000);
        await stop.CancelAsync();
        await run;

        status.Should().Be(HttpStatusCode.Redirect);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Task<HttpResponseMessage> Post(RunningHost host, string path, string? cookie, bool withOrigin, string body = "")
    {
        var content = new StringContent(body, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }
        if (withOrigin)
        {
            request.Headers.Add("Origin", $"http://127.0.0.1:{host.Port}");
        }

        return host.Client.SendAsync(request);
    }
}
