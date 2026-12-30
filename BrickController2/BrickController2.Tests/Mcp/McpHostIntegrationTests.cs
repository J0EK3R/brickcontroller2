using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Security;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Round trips against the real EmbedIO host on the loopback interface (ephemeral ports).
/// </summary>
public class McpHostIntegrationTests : IAsyncLifetime
{
    private readonly McpBuffers _buffers = new();
    private readonly EmbedIoMcpHttpHost _host = new();
    private readonly HttpClient _client = new();
    private readonly McpHttpEndpoint _endpoint;
    private int _port;

    public McpHostIntegrationTests()
    {
        var handler = new McpProtocolHandler(new McpToolRegistry([]), _buffers.Trace);
        _endpoint = new McpHttpEndpoint(handler, new McpAuthenticator(new FixedTokenStore("tok"), _buffers.Time), _buffers.State, _buffers.Trace);
    }

    public async ValueTask InitializeAsync()
    {
        _port = FreePort();
        await _host.StartAsync(_port, _endpoint.HandleAsync);
    }

    public ValueTask DisposeAsync()
    {
        _host.Dispose();
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private Task<HttpResponseMessage> PostAsync(string body, string? token = "tok", int? port = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port ?? _port}/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return _client.SendAsync(request);
    }

    [Fact]
    public async Task FullRoundTrip_InitializeListCallPing()
    {
        var init = await PostAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        var initialized = await PostAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        var list = await PostAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var ping = await PostAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");

        init.StatusCode.Should().Be(HttpStatusCode.OK);
        init.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        init.Headers.Contains("Mcp-Session-Id").Should().BeTrue();
        JsonNode.Parse(await init.Content.ReadAsStringAsync())!["result"]!["serverInfo"]!["name"]!.GetValue<string>().Should().Be("brickcontroller2");
        initialized.StatusCode.Should().Be(HttpStatusCode.Accepted);
        JsonNode.Parse(await list.Content.ReadAsStringAsync())!["result"]!["tools"]!.AsArray().Should().BeEmpty();
        ping.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WithoutOrWithWrongToken_Is401()
    {
        var none = await PostAsync("{}", token: null);
        var wrong = await PostAsync("{}", token: "bad");

        none.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        none.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Get_Is405_Delete_Is200_UnknownPath_Is404()
    {
        var get = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/mcp");
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "tok");
        var delete = new HttpRequestMessage(HttpMethod.Delete, $"http://127.0.0.1:{_port}/mcp");
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "tok");

        (await _client.SendAsync(get)).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await _client.SendAsync(delete)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync($"http://127.0.0.1:{_port}/other")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OversizedBody_Is413()
    {
        var response = await PostAsync(new string('x', McpHttpEndpoint.MaxBodyBytes + 10));

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task VeryLargeBody_StillGetsThe413AnswerInsteadOfABrokenConnection()
    {
        var response = await PostAsync(new string('x', 6 * 1024 * 1024));

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task OversizedBodyWithoutToken_Is401NotRead()
    {
        // 1 MB of text without a token: refused as unauthorized, the body is not even looked at
        var response = await PostAsync(new string('x', 1024 * 1024), token: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RaisedLimit_AcceptsALargeBodyAndStillRefusesLargerOnes()
    {
        // a second host on its own endpoint with the limit of the Linux host's firmware upload
        var limits = new McpHttpLimits(256 * 1024);
        var handler = new McpProtocolHandler(new McpToolRegistry([]), _buffers.Trace);
        var endpoint = new McpHttpEndpoint(handler, new McpAuthenticator(new FixedTokenStore("tok"), _buffers.Time), _buffers.State, _buffers.Trace, limits);
        using var host = new EmbedIoMcpHttpHost();
        var port = FreePort();
        await host.StartAsync(port, endpoint.HandleAsync);
        var padding = new string('a', 200 * 1024);

        var accepted = await PostAsync($$"""{"jsonrpc":"2.0","id":1,"method":"ping","pad":"{{padding}}"}""", port: port);
        var refused = await PostAsync(new string('x', 300 * 1024), port: port);
        var defaultHostRefuses = await PostAsync($$"""{"jsonrpc":"2.0","id":1,"method":"ping","pad":"{{padding}}"}""");

        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        refused.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        defaultHostRefuses.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task GetWithoutBody_IsNotBlockedByBodyReading()
    {
        var get = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/mcp");
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "tok");

        var response = await _client.SendAsync(get).WaitAsync(TimeSpan.FromSeconds(5));

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task InvalidJson_GetsJsonRpcParseError_NotAServerError()
    {
        var response = await PostAsync("{broken");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<int>().Should().Be(-32700);
    }

    [Fact]
    public async Task Restart_OnAnotherPort_WorksAndFreesTheOldPort()
    {
        var newPort = FreePort();

        await _host.StartAsync(newPort, _endpoint.HandleAsync);

        (await PostAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", port: newPort)).StatusCode.Should().Be(HttpStatusCode.OK);
        var old = async () => await PostAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", port: _port);
        await old.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Stop_ClosesThePort_AndStopWhenNotStartedIsHarmless()
    {
        await _host.StopAsync();
        await _host.StopAsync();

        var act = async () => await PostAsync("{}");
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task PortInUse_ThrowsFromStart()
    {
        using var blocker = new TcpListener(IPAddress.Any, 0);
        blocker.Start();
        var busyPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        using var second = new EmbedIoMcpHttpHost();
        var act = async () => await second.StartAsync(busyPort, _endpoint.HandleAsync);

        await act.Should().ThrowAsync<Exception>();
    }
}
