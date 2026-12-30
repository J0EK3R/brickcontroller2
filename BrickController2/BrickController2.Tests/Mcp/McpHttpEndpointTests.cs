using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Security;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpHttpEndpointTests
{
    private const string Ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";

    private readonly McpBuffers _buffers = new();
    private readonly McpHttpEndpoint _endpoint;

    public McpHttpEndpointTests()
    {
        var handler = new McpProtocolHandler(new McpToolRegistry([]), _buffers.Trace);
        var auth = new McpAuthenticator(new FixedTokenStore("tok"), _buffers.Time);
        _endpoint = new McpHttpEndpoint(handler, auth, _buffers.State, _buffers.Trace);
    }

    private static McpHttpRequest Request(string method = "POST", string path = "/mcp", string? auth = "Bearer tok", string body = Ping, string? origin = null, bool tooLarge = false)
        => new(method, path, auth, origin, "pc:8765", "1.2.3.4", body, tooLarge);

    private Task<McpHttpResponse> SendAsync(McpHttpRequest request) => _endpoint.HandleAsync(request, CancellationToken.None);

    [Fact]
    public async Task Post_WithToken_ReturnsJsonRpcAnswer()
    {
        var response = await SendAsync(Request());

        response.StatusCode.Should().Be(200);
        response.Headers!["Content-Type"].Should().Be("application/json");
        JsonNode.Parse(response.Body!)!["result"].Should().NotBeNull();
    }

    [Fact]
    public async Task Post_WithoutToken_Is401WithChallenge()
    {
        var response = await SendAsync(Request(auth: null));

        response.StatusCode.Should().Be(401);
        response.Headers!["WWW-Authenticate"].Should().Be("Bearer");
        response.Body.Should().BeNull();
    }

    [Fact]
    public async Task Get_WithToken_Is405()
    {
        var response = await SendAsync(Request("GET", body: string.Empty));

        response.StatusCode.Should().Be(405);
        response.Headers!["Allow"].Should().Contain("POST");
    }

    [Fact]
    public async Task Delete_EndsSessionWith200()
        => (await SendAsync(Request("DELETE", body: string.Empty))).StatusCode.Should().Be(200);

    [Fact]
    public async Task OtherPath_Is404()
        => (await SendAsync(Request(path: "/other"))).StatusCode.Should().Be(404);

    [Fact]
    public async Task ForeignOrigin_Is403()
        => (await SendAsync(Request(origin: "http://evil.example"))).StatusCode.Should().Be(403);

    [Fact]
    public async Task BodyTooLarge_Is413()
        => (await SendAsync(Request(tooLarge: true))).StatusCode.Should().Be(413);

    [Fact]
    public async Task Unauthorized_NeverReadsTheBody()
    {
        var reads = 0;
        var request = Request(auth: null) with { BodyReader = (_, _) => { reads++; return Task.FromResult((Ping, false)); } };

        var response = await SendAsync(request);

        response.StatusCode.Should().Be(401);
        reads.Should().Be(0);
    }

    [Fact]
    public async Task Authorized_ReadsTheBodyWithTheDefaultLimit()
    {
        var seenLimit = 0;
        var request = Request(body: string.Empty) with { BodyReader = (limit, _) => { seenLimit = limit; return Task.FromResult((Ping, false)); } };

        var response = await SendAsync(request);

        response.StatusCode.Should().Be(200);
        seenLimit.Should().Be(64 * 1024);
    }

    [Fact]
    public async Task HostRaisedLimit_IsPassedToTheReader()
    {
        var endpoint = new McpHttpEndpoint(new McpProtocolHandler(new McpToolRegistry([]), _buffers.Trace),
            new McpAuthenticator(new FixedTokenStore("tok"), _buffers.Time), _buffers.State, _buffers.Trace, new McpHttpLimits(12 * 1024 * 1024));
        var seenLimit = 0;
        var request = Request(body: string.Empty) with { BodyReader = (limit, _) => { seenLimit = limit; return Task.FromResult((Ping, false)); } };

        (await endpoint.HandleAsync(request, CancellationToken.None)).StatusCode.Should().Be(200);

        seenLimit.Should().Be(12 * 1024 * 1024);
    }

    [Fact]
    public async Task ReaderReportingTooLarge_Is413()
    {
        var request = Request(body: string.Empty) with { BodyReader = (_, _) => Task.FromResult((string.Empty, true)) };

        (await SendAsync(request)).StatusCode.Should().Be(413);
    }

    [Fact]
    public async Task StalledBody_Is408AfterTheReadTimeout()
    {
        var endpoint = new McpHttpEndpoint(new McpProtocolHandler(new McpToolRegistry([]), _buffers.Trace),
            new McpAuthenticator(new FixedTokenStore("tok"), _buffers.Time), _buffers.State, _buffers.Trace, new McpHttpLimits(BodyReadTimeout: System.TimeSpan.FromMilliseconds(50)));
        var request = Request(body: string.Empty) with
        {
            BodyReader = async (_, token) => { await Task.Delay(System.Threading.Timeout.Infinite, token); return (string.Empty, false); },
        };

        (await endpoint.HandleAsync(request, CancellationToken.None)).StatusCode.Should().Be(408);
    }

    [Fact]
    public async Task Notification_Is202WithoutBody()
    {
        var response = await SendAsync(Request(body: """{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        response.StatusCode.Should().Be(202);
        response.Body.Should().BeNull();
    }

    [Fact]
    public async Task Initialize_ReturnsSessionIdHeader()
    {
        var response = await SendAsync(Request(body: """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""));

        response.Headers.Should().ContainKey("Mcp-Session-Id");
    }

    [Fact]
    public async Task ManyFailures_Lead_To429()
    {
        McpHttpResponse? last = null;
        for (var i = 0; i < 6; i++)
        {
            last = await SendAsync(Request(auth: "Bearer wrong"));
        }

        last!.StatusCode.Should().Be(429);
        last.Headers.Should().ContainKey("Retry-After");
    }

    [Fact]
    public async Task AuthorizedRequests_AreCounted_RejectedAreNot()
    {
        await SendAsync(Request());
        await SendAsync(Request(auth: null));

        _buffers.State.RequestCount.Should().Be(1);
        _buffers.State.ClientsSeen.Should().Be(1);
    }

    [Fact]
    public async Task RejectedRequest_TraceNeverContainsTheToken()
    {
        await SendAsync(Request(auth: "Bearer super-secret-attempt"));

        var entries = _buffers.Trace.Entries.ReadSince(0, 10).Entries;
        entries.Should().ContainSingle();
        entries[0].Item.Message.Should().NotContain("super-secret-attempt").And.NotContain("tok");
    }
}
