// HTTP server abstraction and the transport neutral request/response records.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.McpServer.Hosting;

/// <summary>
/// An incoming HTTP request reduced to what the MCP endpoint needs.
/// </summary>
/// <param name="Method">HTTP method (upper case).</param>
/// <param name="Path">Absolute path without query string.</param>
/// <param name="Authorization">Value of the Authorization header, or null.</param>
/// <param name="Origin">Value of the Origin header, or null.</param>
/// <param name="Host">Value of the Host header, or null.</param>
/// <param name="RemoteAddress">Address of the client.</param>
/// <param name="Body">Request body as text (empty when there is none).</param>
/// <param name="BodyTooLarge">True when the body exceeded <see cref="McpHttpEndpoint.MaxBodyBytes"/> (Body is then empty).</param>
public sealed record McpHttpRequest(
    string Method,
    string Path,
    string? Authorization,
    string? Origin,
    string? Host,
    string RemoteAddress,
    string Body,
    bool BodyTooLarge = false);

/// <summary>
/// The answer to an <see cref="McpHttpRequest"/>.
/// </summary>
/// <param name="StatusCode">HTTP status code.</param>
/// <param name="Body">Response body (null for none).</param>
/// <param name="Headers">Additional response headers.</param>
public sealed record McpHttpResponse(int StatusCode, string? Body = null, IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// Callback that answers one request.
/// </summary>
/// <param name="request">The request.</param>
/// <param name="cancellationToken">Cancelled when the server stops.</param>
public delegate Task<McpHttpResponse> McpHttpHandler(McpHttpRequest request, CancellationToken cancellationToken);

/// <summary>
/// A minimal HTTP server hosting the MCP endpoint. The implementation can be replaced (e.g. by a TcpListener based one)
/// without touching the protocol code.
/// </summary>
public interface IMcpHttpHost : IDisposable
{
    /// <summary>
    /// Starts listening on all interfaces.
    /// </summary>
    /// <param name="port">TCP port.</param>
    /// <param name="handler">Callback answering the requests.</param>
    /// <exception cref="Exception">Thrown when the port cannot be opened (e.g. already in use).</exception>
    Task StartAsync(int port, McpHttpHandler handler);

    /// <summary>
    /// Stops listening; running requests are cancelled. Safe to call when not started.
    /// </summary>
    Task StopAsync();
}
