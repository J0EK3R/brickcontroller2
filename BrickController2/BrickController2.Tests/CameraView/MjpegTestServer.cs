// Minimal in-process HTTP server for the stream tests (TcpListener, no Kestrel): one scripted handler per connection.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// One accepted connection of the <see cref="MjpegTestServer"/>.
/// </summary>
internal sealed class ServerConnection(TcpClient client, CancellationToken stop)
{
    private readonly NetworkStream _stream = client.GetStream();

    /// <summary>
    /// Cancelled when the server shuts down.
    /// </summary>
    public CancellationToken Stop => stop;

    /// <summary>
    /// Reads the request head (up to the empty line) and returns it as text.
    /// </summary>
    public async Task<string> ReadRequestAsync()
    {
        var text = new StringBuilder();
        var one = new byte[1];
        while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await _stream.ReadAsync(one, stop) == 0)
            {
                break;
            }

            text.Append((char)one[0]);
        }

        return text.ToString();
    }

    /// <summary>
    /// Sends the status line and headers of a streaming response.
    /// </summary>
    public Task WriteHeadersAsync(string contentType = "multipart/x-mixed-replace; boundary=frame", string status = "200 OK")
        => WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nConnection: close\r\n\r\n"));

    /// <summary>
    /// Sends one multipart part with a JPEG and Content-Length.
    /// </summary>
    public Task WriteFrameAsync(byte[] jpeg)
    {
        var head = Encoding.ASCII.GetBytes($"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n");
        var all = new byte[head.Length + jpeg.Length + 2];
        head.CopyTo(all, 0);
        jpeg.CopyTo(all, head.Length);
        all[^2] = (byte)'\r';
        all[^1] = (byte)'\n';
        return WriteAsync(all);
    }

    /// <summary>
    /// Writes raw bytes.
    /// </summary>
    public async Task WriteAsync(byte[] data) => await _stream.WriteAsync(data, stop);

    /// <summary>
    /// Closes the connection.
    /// </summary>
    public void Close() => client.Close();
}

/// <summary>
/// Local HTTP server on a free port; every connection runs the handler given to the constructor.
/// </summary>
internal sealed class MjpegTestServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<ServerConnection, int, Task> _handler;
    private readonly List<Task> _tasks = [];
    private int _connections;
    private int _open;

    /// <summary>
    /// Starts listening.
    /// </summary>
    /// <param name="handler">Script run per connection; gets the connection and its 1-based index.</param>
    public MjpegTestServer(Func<ServerConnection, int, Task> handler)
    {
        _handler = handler;
        _listener.Start();
        _tasks.Add(Task.Run(AcceptLoopAsync));
    }

    /// <summary>
    /// URL of the stream endpoint.
    /// </summary>
    public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/stream.mjpeg");

    /// <summary>
    /// Number of connections accepted so far.
    /// </summary>
    public int ConnectionCount => Volatile.Read(ref _connections);

    /// <summary>
    /// Number of connections whose handler is still running.
    /// </summary>
    public int OpenConnections => Volatile.Read(ref _open);

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var index = Interlocked.Increment(ref _connections);
                lock (_tasks)
                {
                    _tasks.Add(Task.Run(() => RunHandlerAsync(client, index)));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
    }

    private async Task RunHandlerAsync(TcpClient client, int index)
    {
        Interlocked.Increment(ref _open);
        try
        {
            await _handler(new ServerConnection(client, _stop.Token), index);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client went away or the test ended.
        }
        finally
        {
            client.Close();
            Interlocked.Decrement(ref _open);
        }
    }

    /// <summary>
    /// Stops the server and closes all connections.
    /// </summary>
    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            Task.WaitAll(_tasks.ToArray(), TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // handler tasks end with cancellation
        }
    }
}
