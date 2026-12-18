using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpProtocolHandlerTests
{
    private sealed class EchoTool : IMcpTool
    {
        public string Name => "echo";
        public string Description => "Echoes the text.";
        public bool IsReadOnly => true;
        public JsonObject CreateInputSchema() => new() { ["type"] = "object" };

        public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
            => Task.FromResult(new JsonObject { ["text"] = arguments.GetRequiredString("text") });
    }

    private sealed class FailingTool(Exception exception) : IMcpTool
    {
        public string Name => "fail";
        public string Description => "Always fails.";
        public bool IsReadOnly => true;
        public JsonObject CreateInputSchema() => new() { ["type"] = "object" };

        public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken) => throw exception;
    }

    private readonly McpBuffers _buffers = new();
    private readonly McpProtocolHandler _handler;

    public McpProtocolHandlerTests()
    {
        _handler = new McpProtocolHandler(
            new McpToolRegistry([new EchoTool(), new FailingTool(new McpToolException("device missing")), new CrashingTool()]),
            _buffers.Trace);
    }

    private sealed class CrashingTool : IMcpTool
    {
        public string Name => "crash";
        public string Description => "Throws an unexpected exception.";
        public bool IsReadOnly => true;
        public JsonObject CreateInputSchema() => new() { ["type"] = "object" };

        public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken) => throw new InvalidOperationException("boom");
    }

    private async Task<(McpReply Reply, JsonObject? Json)> SendAsync(string body)
    {
        var reply = await _handler.HandleAsync(body, CancellationToken.None);
        return (reply, reply.Body is null ? null : JsonNode.Parse(reply.Body)!.AsObject());
    }

    [Fact]
    public async Task Initialize_EchoesSupportedProtocolVersionAndHandsOutSession()
    {
        var (reply, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""");

        reply.StatusCode.Should().Be(200);
        reply.SessionId.Should().NotBeNullOrEmpty();
        json!["id"]!.GetValue<int>().Should().Be(1);
        json["result"]!["protocolVersion"]!.GetValue<string>().Should().Be("2024-11-05");
        json["result"]!["serverInfo"]!["name"]!.GetValue<string>().Should().Be("brickcontroller2");
        json["result"]!["serverInfo"]!["version"]!.GetValue<string>().Should().Be(McpServerVersion.Current);
        json["result"]!["capabilities"]!["tools"].Should().NotBeNull();
    }

    [Fact]
    public async Task Initialize_UnknownVersion_AnswersWithNewestSupported()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":"a","method":"initialize","params":{"protocolVersion":"1999-01-01"}}""");

        json!["result"]!["protocolVersion"]!.GetValue<string>().Should().Be("2025-06-18");
        json["id"]!.GetValue<string>().Should().Be("a");
    }

    [Fact]
    public async Task Notification_GetsNoBody()
    {
        var (reply, _) = await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        reply.StatusCode.Should().Be(202);
        reply.Body.Should().BeNull();
    }

    [Fact]
    public async Task ClientResponse_IsAcknowledged()
    {
        var (reply, _) = await SendAsync("""{"jsonrpc":"2.0","id":5,"result":{}}""");

        reply.StatusCode.Should().Be(202);
    }

    [Fact]
    public async Task Ping_ReturnsEmptyResult()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");

        json!["result"]!.AsObject().Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidJson_ReturnsParseError()
    {
        var (_, json) = await SendAsync("{not json");

        json!["error"]!["code"]!.GetValue<int>().Should().Be(-32700);
    }

    [Fact]
    public async Task Batch_IsRejectedAsInvalidRequest()
    {
        var (_, json) = await SendAsync("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]""");

        json!["error"]!["code"]!.GetValue<int>().Should().Be(-32600);
    }

    [Fact]
    public async Task MissingMethod_ReturnsInvalidRequest()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1}""");

        json!["error"]!["code"]!.GetValue<int>().Should().Be(-32600);
    }

    [Fact]
    public async Task UnknownMethod_ReturnsMethodNotFound()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"resources/list"}""");

        json!["error"]!["code"]!.GetValue<int>().Should().Be(-32601);
    }

    [Fact]
    public async Task ToolsList_ContainsSchemaAndAnnotations()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        var tools = json!["result"]!["tools"]!.AsArray();
        tools.Should().HaveCount(3);
        var echo = tools[1]!; // ordered by name: crash, echo, fail
        echo["name"]!.GetValue<string>().Should().Be("echo");
        echo["inputSchema"]!["type"]!.GetValue<string>().Should().Be("object");
        echo["annotations"]!["readOnlyHint"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task ToolsCall_ReturnsStructuredAndTextContent()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"echo","arguments":{"text":"hi"}}}""");

        var result = json!["result"]!;
        result["isError"]!.GetValue<bool>().Should().BeFalse();
        result["structuredContent"]!["text"]!.GetValue<string>().Should().Be("hi");
        result["content"]![0]!["type"]!.GetValue<string>().Should().Be("text");
        JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!["text"]!.GetValue<string>().Should().Be("hi");
    }

    [Fact]
    public async Task ToolsCall_UnknownTool_ReturnsInvalidParams()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"nope"}}""");

        json!["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
    }

    [Fact]
    public async Task ToolsCall_MissingRequiredArgument_ReturnsInvalidParams()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"echo","arguments":{}}}""");

        json!["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
    }

    [Fact]
    public async Task ToolsCall_ArgumentsNotAnObject_ReturnsInvalidParams()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"echo","arguments":[1]}}""");

        json!["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
    }

    [Fact]
    public async Task ToolsCall_ToolException_BecomesIsError()
    {
        var (_, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"fail"}}""");

        json!["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        json["result"]!["content"]![0]!["text"]!.GetValue<string>().Should().Be("device missing");
        json["error"].Should().BeNull();
    }

    [Fact]
    public async Task ToolsCall_UnexpectedException_NeverCrashesTheServer()
    {
        var (reply, json) = await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"crash"}}""");

        reply.StatusCode.Should().Be(200);
        json!["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        json["result"]!["content"]![0]!["text"]!.GetValue<string>().Should().Contain("boom");
    }

    [Fact]
    public async Task ToolsCall_IsWrittenToTrace()
    {
        await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"echo","arguments":{"text":"x"}}}""");

        _buffers.Trace.Entries.ReadSince(0, 10).Entries.Should().ContainSingle(e => e.Item.Source == "mcp" && e.Item.Message.Contains("echo"));
    }
}
