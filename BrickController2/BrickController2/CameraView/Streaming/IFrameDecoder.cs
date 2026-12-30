// Platform-neutral contract for turning one JPEG frame into a drawable image.
using System;
using System.Threading;
using Microsoft.Maui.Graphics;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// A decoded picture owned by whoever receives it; disposing releases the pixels (or returns them to a pool).
/// </summary>
public interface IDecodedFrame : IDisposable
{
    /// <summary>
    /// Width in pixels.
    /// </summary>
    int Width { get; }

    /// <summary>
    /// Height in pixels.
    /// </summary>
    int Height { get; }

    /// <summary>
    /// Registers one more holder of the frame; every holder calls <see cref="IDisposable.Dispose"/> once and the pixels
    /// are released after the last of them (a stream can be shown by two views at once while a page change is under way).
    /// </summary>
    void AddReference();
}

/// <summary>
/// A decoded frame backed by a Microsoft.Maui.Graphics image (drawn by the GraphicsView surface).
/// </summary>
public sealed class MauiDecodedFrame(IImage image) : IDecodedFrame
{
    private int _references = 1;

    /// <summary>
    /// The platform image.
    /// </summary>
    public IImage Image { get; } = image;

    /// <inheritdoc />
    public int Width => (int)Image.Width;

    /// <inheritdoc />
    public int Height => (int)Image.Height;

    /// <inheritdoc />
    public void AddReference() => Interlocked.Increment(ref _references);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            Image.Dispose();
        }
    }
}

/// <summary>
/// Decodes JPEG frames. Implemented once per platform (Android, iOS, Windows) because the platform image
/// classes are not available to the shared project.
/// Called from a background thread, never concurrently.
/// </summary>
public interface IFrameDecoder
{
    /// <summary>
    /// Decodes a JPEG; the caller owns (and disposes) the returned frame.
    /// </summary>
    /// <param name="jpeg">The encoded frame; only valid during the call.</param>
    /// <returns>The frame, or null when the data cannot be decoded.</returns>
    IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg);
}
