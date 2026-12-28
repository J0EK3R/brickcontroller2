// One camera's stream as the hub sees it: start, stop and the player the views draw from.
using System;
using System.Threading.Tasks;
using BrickController2.CameraView.Settings;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// A stream of one camera that can be started and stopped again and again. The hub works against this contract so it can
/// be tested without a network.
/// </summary>
public interface ICameraStream
{
    /// <summary>
    /// The player whose frames the views show; the same object for the whole life of the stream.
    /// </summary>
    StreamPlayer Player { get; }

    /// <summary>
    /// True between <see cref="Start"/> and the end of <see cref="StopAsync"/>.
    /// </summary>
    bool IsRunning { get; }

    /// <summary>
    /// Opens the connection (no-op when running).
    /// </summary>
    void Start();

    /// <summary>
    /// Closes the connection and waits until all work ended (no-op when stopped).
    /// </summary>
    Task StopAsync();
}

/// <summary>
/// Creates the stream of a camera.
/// </summary>
public interface ICameraStreamFactory
{
    /// <summary>
    /// Creates a stopped stream for the camera's URL.
    /// </summary>
    ICameraStream Create(CameraEntry camera);
}

/// <summary>
/// The real stream: an MJPEG <see cref="StreamPlayer"/> for the URL of the camera.
/// </summary>
public sealed class CameraStream : ICameraStream
{
    private readonly Uri _uri;

    /// <summary>
    /// Creates the stream; nothing runs until <see cref="Start"/>.
    /// </summary>
    public CameraStream(CameraEntry camera, IFrameDecoder decoder)
    {
        _uri = new Uri(camera.Url);
        Player = new StreamPlayer(decoder, TimeProvider.System);
    }

    /// <inheritdoc />
    public StreamPlayer Player { get; }

    /// <inheritdoc />
    public bool IsRunning => Player.IsRunning;

    /// <inheritdoc />
    public void Start()
    {
        if (!Player.IsRunning)
        {
            Player.Start(_uri);
        }
    }

    /// <inheritdoc />
    public Task StopAsync() => Player.StopAsync();
}

/// <summary>
/// Creates <see cref="CameraStream"/> objects with a decoder of their own (a decoder is never used by two streams).
/// </summary>
public sealed class CameraStreamFactory(Func<IFrameDecoder> decoderFactory) : ICameraStreamFactory
{
    /// <inheritdoc />
    public ICameraStream Create(CameraEntry camera) => new CameraStream(camera, decoderFactory());
}
