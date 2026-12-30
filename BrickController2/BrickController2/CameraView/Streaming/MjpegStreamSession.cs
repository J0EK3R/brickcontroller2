// Connect / read / reconnect loop for one MJPEG URL. Frames go into a LatestFrameSlot, never into a queue.
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Timeouts and limits of an <see cref="MjpegStreamSession"/>.
/// </summary>
public sealed class MjpegSessionOptions
{
    /// <summary>
    /// Time allowed for connecting and receiving the response headers.
    /// </summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// A connection that delivers no complete frame for this long is closed and reopened (watchdog).
    /// </summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Largest accepted frame.
    /// </summary>
    public int MaxFrameBytes { get; init; } = MjpegFrameParser.DefaultMaxFrameBytes;

    /// <summary>
    /// Size of the TCP receive buffer; small, so the network does not buffer old frames behind a slow reader.
    /// </summary>
    public int ReceiveBufferBytes { get; init; } = 64 * 1024;
}

/// <summary>
/// Streams one MJPEG URL: connects with a plain-socket HTTP handler (no platform cleartext or ATS policy applies),
/// parses the frames, publishes each into the slot and reconnects with back-off after any failure.
/// </summary>
public sealed class MjpegStreamSession
{
    private readonly Uri _uri;
    private readonly LatestFrameSlot _slot;
    private readonly StreamHealth _health;
    private readonly ReconnectPolicy _policy;
    private readonly MjpegSessionOptions _options;
    private readonly TimeProvider _time;
    private long _framesReceived;
    private long _frameBytes;
    private long _connectionAttempts;
    private long _connectedNow;

    /// <summary>
    /// Creates a session; nothing happens until <see cref="RunAsync"/> is called.
    /// </summary>
    public MjpegStreamSession(
        Uri uri,
        LatestFrameSlot slot,
        StreamHealth health,
        ReconnectPolicy policy,
        MjpegSessionOptions options,
        TimeProvider time)
    {
        _uri = uri;
        _slot = slot;
        _health = health;
        _policy = policy;
        _options = options;
        _time = time;
    }

    /// <summary>
    /// Number of frames received.
    /// </summary>
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    /// <summary>
    /// Sum of the sizes of all received frames in bytes.
    /// </summary>
    public long FrameBytes => Interlocked.Read(ref _frameBytes);

    /// <summary>
    /// Number of connection attempts so far (the first one included).
    /// </summary>
    public long ConnectionAttempts => Interlocked.Read(ref _connectionAttempts);

    /// <summary>
    /// True while a response is open.
    /// </summary>
    public bool IsConnected => Interlocked.Read(ref _connectedNow) != 0;

    /// <summary>
    /// Short description of the last failure (never contains the URL), empty when there was none.
    /// </summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// Runs until the token is cancelled: connect, read frames, on any failure wait and start over.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                Interlocked.Increment(ref _connectionAttempts);
                _health.OnConnectionStarted();
                await ReadOneConnectionAsync(client, cancellationToken).ConfigureAwait(false);
                LastError = "stream ended";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                LastError = "timeout";
            }
            catch (Exception ex)
            {
                // Any other failure (also an unexpected one from the HTTP stack) means: reconnect, never die.
                // Only the type is kept: messages of the HTTP stack can contain the host name.
                LastError = ex.GetType().Name;
            }

            Interlocked.Exchange(ref _connectedNow, 0);
            _health.OnConnectionFailed();
            try
            {
                await Task.Delay(_policy.NextDelay(), _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Interlocked.Exchange(ref _connectedNow, 0);
    }

    /// <summary>
    /// One connection: request, check the response, read frames until it breaks.
    /// </summary>
    private async Task ReadOneConnectionAsync(HttpClient client, CancellationToken cancellationToken)
    {
        // One linked source per connection; CancelAfter is re-armed before every wait (watchdog).
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        watchdog.CancelAfter(_options.ConnectTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, _uri);
        request.Headers.TryAddWithoutValidation("Accept", "multipart/x-mixed-replace, image/jpeg");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)
            && !mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("unexpected content type");
        }

        Interlocked.Exchange(ref _connectedNow, 1);
        await using var body = await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false);
        using var parser = new MjpegFrameParser(body, _options.MaxFrameBytes);
        while (true)
        {
            watchdog.CancelAfter(_options.ReadTimeout);
            if (!await parser.ReadFrameAsync(watchdog.Token).ConfigureAwait(false))
            {
                return;
            }

            OnFrame(parser);
        }
    }

    private void OnFrame(MjpegFrameParser parser)
    {
        // The freshness state is updated by whoever decodes the frame, not here: a received frame is no picture yet.
        _slot.Publish(parser.Frame.Span, Stopwatch.GetTimestamp(), _health.Generation);
        _policy.Reset();
        LastError = string.Empty;
        Interlocked.Increment(ref _framesReceived);
        Interlocked.Add(ref _frameBytes, parser.Frame.Length);
    }

    /// <summary>
    /// Builds the HTTP client on the managed socket handler with a small receive buffer.
    /// </summary>
    private HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = _options.ConnectTimeout,
            UseProxy = false,
            ConnectCallback = ConnectAsync,
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        // A name with several addresses (one of them stale) must not cost a full connect timeout per dead address.
        var socket = await StaggeredConnector.ConnectAsync(
            context.DnsEndPoint.Host,
            context.DnsEndPoint.Port,
            s =>
            {
                s.NoDelay = true;
                s.ReceiveBufferSize = _options.ReceiveBufferBytes;
            },
            cancellationToken).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }
}
