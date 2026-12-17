// The MCP HTTP endpoint (POST /mcp): authorization, method handling and size/time limits. Server independent.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Security;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Hosting;

/// <summary>
/// Implements the Streamable HTTP transport rules for the single endpoint <c>/mcp</c> on top of
/// <see cref="McpProtocolHandler"/>. Answers are plain <c>application/json</c> (no event stream).
/// </summary>
public sealed class McpHttpEndpoint
{
    /// <summary>
    /// Path of the endpoint.
    /// </summary>
    public const string Path = "/mcp";

    /// <summary>
    /// Largest accepted request body.
    /// </summary>
    public const int MaxBodyBytes = 64 * 1024;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly McpProtocolHandler _protocol;
    private readonly McpAuthenticator _authenticator;
    private readonly McpRuntimeState _state;
    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the endpoint.
    /// </summary>
    /// <param name="protocol">JSON-RPC handler.</param>
    /// <param name="authenticator">Request authorization.</param>
    /// <param name="state">Counters.</param>
    /// <param name="trace">Receives security events (without secrets).</param>
    public McpHttpEndpoint(McpProtocolHandler protocol, McpAuthenticator authenticator, McpRuntimeState state, TraceBuffer trace)
    {
        _protocol = protocol;
        _authenticator = authenticator;
        _state = state;
        _trace = trace;
    }

    /// <summary>
    /// Answers one HTTP request.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancelled when the server stops.</param>
    public async Task<McpHttpResponse> HandleAsync(McpHttpRequest request, CancellationToken cancellationToken)
    {
        if (request.Path != Path)
        {
            return new McpHttpResponse(404);
        }

        var auth = _authenticator.Authorize(request.Authorization, request.Origin, request.Host, request.RemoteAddress);
        if (auth != AuthStatus.Ok)
        {
            return Reject(auth, request.RemoteAddress);
        }

        _state.RegisterRequest(request.RemoteAddress);

        return request.Method switch
        {
            "POST" => await PostAsync(request, cancellationToken),
            // Session end: we keep no session state, so there is nothing to clean up.
            "DELETE" => new McpHttpResponse(200),
            // No server initiated event stream is offered.
            _ => new McpHttpResponse(405, null, new Dictionary<string, string> { ["Allow"] = "POST, DELETE" }),
        };
    }

    private McpHttpResponse Reject(AuthStatus status, string remoteAddress)
    {
        // Only the address is traced, never header values.
        _trace.Add(LogLevel.Warning, "mcp", $"request rejected ({status}) from {remoteAddress}");
        return status switch
        {
            AuthStatus.Forbidden => new McpHttpResponse(403),
            AuthStatus.TooManyRequests => new McpHttpResponse(429, null, new Dictionary<string, string> { ["Retry-After"] = "30" }),
            _ => new McpHttpResponse(401, null, new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer" }),
        };
    }

    private async Task<McpHttpResponse> PostAsync(McpHttpRequest request, CancellationToken cancellationToken)
    {
        if (request.BodyTooLarge)
        {
            return new McpHttpResponse(413);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            var reply = await _protocol.HandleAsync(request.Body, timeout.Token);
            var headers = new Dictionary<string, string>();
            if (reply.SessionId is not null)
            {
                headers["Mcp-Session-Id"] = reply.SessionId;
            }

            if (reply.Body is not null)
            {
                headers["Content-Type"] = "application/json";
            }

            return new McpHttpResponse(reply.StatusCode, reply.Body, headers);
        }
        catch (OperationCanceledException)
        {
            return new McpHttpResponse(503);
        }
    }
}
