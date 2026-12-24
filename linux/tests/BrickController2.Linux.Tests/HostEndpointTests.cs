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

    private RunningHost(int port)
    {
        Port = port;
        Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
        };
        _run = HostRunner.RunAsync(["--simulate", "--data-dir", _dir.Path, "--url", $"http://127.0.0.1:{port}"],
            TextWriter.Null, TextWriter.Null, _stop.Token);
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
    public static async Task<RunningHost> StartAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var host = new RunningHost(port);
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

    private static Task<HttpResponseMessage> Post(RunningHost host, string path, string cookie, bool withOrigin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent([]) };
        request.Headers.Add("Cookie", cookie);
        if (withOrigin)
        {
            request.Headers.Add("Origin", $"http://127.0.0.1:{host.Port}");
        }

        return host.Client.SendAsync(request);
    }
}
