// IMcpHttpHost implementation on EmbedIO (managed listener: no URL reservation / admin rights needed on Windows).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO;

namespace BrickController2.McpServer.Hosting;

/// <summary>
/// Hosts the MCP endpoint with an EmbedIO <see cref="WebServer"/> listening on all interfaces.
/// </summary>
public sealed class EmbedIoMcpHttpHost : IMcpHttpHost
{
    private readonly object _lock = new();
    private WebServer? _server;
    private CancellationTokenSource? _cts;

    /// <inheritdoc />
    public async Task StartAsync(int port, McpHttpHandler handler)
    {
        await StopAsync();

        var cts = new CancellationTokenSource();
        var server = new WebServer(options => options
            .WithUrlPrefix($"http://*:{port}/")
            .WithMode(HttpListenerMode.EmbedIO))
            .WithModule(new McpWebModule(handler, cts.Token));

        // RunAsync starts the listener and completes only when the server stops; a bind failure (port in use)
        // surfaces as an exception of that task, so wait until the server is listening or the task failed.
        var run = server.RunAsync(cts.Token);
        try
        {
            while (server.State != WebServerState.Listening)
            {
                if (run.IsCompleted)
                {
                    await run; // rethrows the startup failure
                    throw new InvalidOperationException("The web server stopped during startup.");
                }

                await Task.Delay(10);
            }
        }
        catch
        {
            cts.Cancel();
            server.Dispose();
            cts.Dispose();
            throw;
        }

        lock (_lock)
        {
            _server = server;
            _cts = cts;
        }

        // Observe the run task so a later failure is never an unobserved exception.
        _ = run.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <inheritdoc />
    public Task StopAsync()
    {
        WebServer? server;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            server = _server;
            cts = _cts;
            _server = null;
            _cts = null;
        }

        cts?.Cancel();
        server?.Dispose();
        cts?.Dispose();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    /// <summary>
    /// EmbedIO module that converts the HTTP context to <see cref="McpHttpRequest"/> and writes the <see cref="McpHttpResponse"/>.
    /// </summary>
    private sealed class McpWebModule : WebModuleBase
    {
        private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(10);

        private readonly McpHttpHandler _handler;
        private readonly CancellationToken _stopToken;

        public McpWebModule(McpHttpHandler handler, CancellationToken stopToken)
            : base("/")
        {
            _handler = handler;
            _stopToken = stopToken;
        }

        /// <inheritdoc />
        public override bool IsFinalHandler => true;

        /// <inheritdoc />
        protected override async Task OnRequestAsync(IHttpContext context)
        {
            var http = context.Request;
            // Only POST carries a body; a stalled client must not hold the request forever.
            var body = string.Empty;
            var tooLarge = false;
            if (http.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
                readTimeout.CancelAfter(BodyReadTimeout);
                try
                {
                    (body, tooLarge) = await ReadBodyAsync(http.InputStream, McpHttpEndpoint.MaxBodyBytes, readTimeout.Token);
                }
                catch (OperationCanceledException)
                {
                    context.Response.StatusCode = 408;
                    return;
                }
            }


            var request = new McpHttpRequest(
                http.HttpMethod.ToUpperInvariant(),
                http.Url.AbsolutePath,
                NullIfEmpty(http.Headers["Authorization"]),
                NullIfEmpty(http.Headers["Origin"]),
                NullIfEmpty(http.Headers["Host"]),
                http.RemoteEndPoint.Address.ToString(),
                body,
                tooLarge);

            McpHttpResponse response;
            try
            {
                response = await _handler(request, _stopToken);
            }
            catch (Exception)
            {
                // The handler is expected not to throw; never let an exception escape into the listener.
                response = new McpHttpResponse(500);
            }

            context.Response.StatusCode = response.StatusCode;
            foreach (var (name, value) in response.Headers ?? new Dictionary<string, string>())
            {
                if (name == "Content-Type")
                {
                    context.Response.ContentType = value;
                }
                else
                {
                    context.Response.Headers[name] = value;
                }
            }

            if (response.Body is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(response.Body);
                context.Response.ContentEncoding = Encoding.UTF8;
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, _stopToken);
            }
        }

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

        /// <summary>
        /// Reads the body as UTF-8 text but gives up after <paramref name="limit"/> bytes.
        /// </summary>
        private static async Task<(string Body, bool TooLarge)> ReadBodyAsync(Stream input, int limit, CancellationToken token)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await input.ReadAsync(chunk, token)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return (string.Empty, true);
                }

                buffer.Write(chunk, 0, read);
            }

            return (Encoding.UTF8.GetString(buffer.ToArray()), false);
        }
    }
}
