// Ties one stream together: session (network) -> slot -> decoder loop -> subscribers (the drawing surface).
using System;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Plays one MJPEG URL: runs the network session and a decoder loop that always decodes the newest frame only.
/// The decoded images are handed to <see cref="FrameDecoded"/> on a background thread; the subscriber owns them.
/// </summary>
public sealed class StreamPlayer
{
    private readonly TimeProvider _time;
    private CancellationTokenSource? _cts;
    private Task? _sessionTask;
    private Task? _pumpTask;
    private Task? _keepAliveTask;

    /// <summary>
    /// Creates a player; nothing runs until <see cref="Start"/>.
    /// </summary>
    public StreamPlayer(IFrameDecoder decoder, TimeProvider time)
    {
        Decoder = decoder;
        _time = time;
        Slot = new LatestFrameSlot();
        Health = new StreamHealth(time);
    }

    /// <summary>
    /// Raised for every decoded frame (background thread); every handler owns one reference of the frame and disposes it.
    /// </summary>
    public event Action<IDecodedFrame>? FrameDecoded;

    /// <summary>
    /// The decoder used for new frames; one decoder per player (a decoder is never used concurrently).
    /// </summary>
    public IFrameDecoder Decoder { get; set; }

    /// <summary>
    /// Hand-over slot between network and decoder.
    /// </summary>
    public LatestFrameSlot Slot { get; }

    /// <summary>
    /// Freshness of the picture.
    /// </summary>
    public StreamHealth Health { get; }

    /// <summary>
    /// The running session, null when stopped.
    /// </summary>
    public MjpegStreamSession? Session { get; private set; }

    /// <summary>
    /// True between <see cref="Start"/> and <see cref="StopAsync"/>.
    /// </summary>
    public bool IsRunning => _cts is not null;

    /// <summary>
    /// Starts streaming from the URL (stops a running stream first is the caller's job).
    /// </summary>
    public void Start(Uri uri, MjpegSessionOptions? options = null)
    {
        if (_cts is not null)
        {
            throw new InvalidOperationException("Already running.");
        }

        // Synchronous, so that the old picture cannot look live between this call and the first work of the session.
        Health.Start();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        Session = new MjpegStreamSession(uri, Slot, Health, new ReconnectPolicy(), options ?? new MjpegSessionOptions(), _time);
        var session = Session;
        _sessionTask = Task.Run(() => session.RunAsync(token));
        _pumpTask = Task.Run(() => PumpAsync(token));
        _keepAliveTask = Task.Run(() => RadioKeepAlive.RunAsync(uri.Host, token));
    }

    /// <summary>
    /// Stops the session and the decoder loop and waits until all ended.
    /// </summary>
    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        try
        {
            await Task.WhenAll(_sessionTask!, _pumpTask!, _keepAliveTask!).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A task that failed on its own must not keep the player "running" for ever.
            LastError = ex.GetType().Name;
        }
        finally
        {
            cts.Dispose();
            _cts = null;
        }
    }

    /// <summary>
    /// Type name of the last exception that was swallowed by the decoder loop or by a subscriber; never a message.
    /// </summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// Decoder loop: wait for a frame, take the newest, decode, publish. A failing frame is skipped, the loop goes on.
    /// </summary>
    private async Task PumpAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Slot.WaitAsync(token).ConfigureAwait(false);
                if (Slot.TryTake(out var frame) && frame.Generation == Health.Generation)
                {
                    // A frame of an older connection is dropped without decoding.
                    ProcessFrame(frame);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stop requested
        }
    }

    /// <summary>
    /// Decodes one frame and hands it to the subscribers. Freshness is only reported for a frame that was decoded and
    /// accepted by at least one subscriber (or when nobody is subscribed), and only while its connection is current.
    /// </summary>
    private void ProcessFrame(SlotFrame frame)
    {
        var generation = frame.Generation;
        IDecodedFrame? image;
        try
        {
            image = Decoder.Decode(frame.Data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.GetType().Name;
            return;
        }

        if (image is null)
        {
            // A damaged frame is skipped, the next one replaces it.
            return;
        }

        if (generation != Health.Generation)
        {
            // The connection ended while the frame was decoded.
            image.Dispose();
            return;
        }

        var subscribers = FrameDecoded?.GetInvocationList();
        if (subscribers is null)
        {
            // Nobody draws: give the pixels back right away.
            image.Dispose();
            Health.OnFrameDecoded(generation);
            return;
        }

        // Every subscriber disposes the frame once; the references are added before the first one runs.
        for (var i = 1; i < subscribers.Length; i++)
        {
            image.AddReference();
        }

        var delivered = 0;
        foreach (var subscriber in subscribers)
        {
            try
            {
                ((Action<IDecodedFrame>)subscriber)(image);
                delivered++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The subscriber failed before it took over the frame: release its reference.
                LastError = ex.GetType().Name;
                image.Dispose();
            }
        }

        // After the delivery: when the state turns Live, every surface already holds the new picture.
        if (delivered > 0)
        {
            Health.OnFrameDecoded(generation);
        }
    }
}
