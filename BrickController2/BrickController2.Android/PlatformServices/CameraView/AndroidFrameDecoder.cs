// Android implementation of IFrameDecoder: SkiaSharp decodes straight into a small pool of reused Android bitmaps.
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Android.Graphics;
using Android.Runtime;
using BrickController2.CameraView.Streaming;
using SkiaSharp;

namespace BrickController2.Droid.PlatformServices.CameraView;

/// <summary>
/// A decoded frame that owns one pooled Android bitmap; disposing hands the bitmap back to the
/// decoder so the next frame is decoded into it (no allocation per frame).
/// </summary>
public sealed class PooledBitmapFrame : IDecodedFrame
{
    private readonly AndroidFrameDecoder _owner;
    private int _references;

    internal PooledBitmapFrame(AndroidFrameDecoder owner, Bitmap bitmap)
    {
        _owner = owner;
        Bitmap = bitmap;
    }

    /// <summary>
    /// The decoded pixels (valid until the frame is disposed).
    /// </summary>
    public Bitmap Bitmap { get; }

    /// <inheritdoc />
    public int Width => Bitmap.Width;

    /// <inheritdoc />
    public int Height => Bitmap.Height;

    internal void MarkInUse() => Volatile.Write(ref _references, 1);

    /// <inheritdoc />
    public void AddReference() => Interlocked.Increment(ref _references);

    /// <summary>
    /// Gives up one reference; the last one returns the bitmap to the pool.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            _owner.Release(this);
        }
    }
}

/// <summary>
/// Decodes JPEG frames with SkiaSharp (libjpeg-turbo) straight into the pixel memory of pooled Android bitmaps:
/// no managed pixel buffer, no copy and no allocation per frame once the pool is filled.
/// A bitmap that is shown or waiting to be shown is never decoded into, because it is not back in the pool yet.
/// (BitmapFactory was measured to need about twice the decode time on the test phone.)
/// </summary>
public sealed class AndroidFrameDecoder : IFrameDecoder
{
    private const int PoolSize = 3;

    private readonly ConcurrentQueue<PooledBitmapFrame> _free = new();

    /// <inheritdoc />
    public IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg)
    {
        using var data = SKData.CreateCopy(jpeg.Span);
        using var codec = SKCodec.Create(data);
        if (codec is null)
        {
            return null;
        }

        var size = codec.Info;
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var frame = RentBitmap(size.Width, size.Height);
        var env = JNIEnv.Handle;
        if (NativeMethods.AndroidBitmap_lockPixels(env, frame.Bitmap.Handle, out var pixels) != 0)
        {
            frame.Dispose();
            return null;
        }

        var result = codec.GetPixels(info, pixels, frame.Bitmap.RowBytes, SKCodecOptions.Default);
        NativeMethods.AndroidBitmap_unlockPixels(env, frame.Bitmap.Handle);
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            frame.Dispose();
            return null;
        }

        return frame;
    }

    /// <summary>
    /// Puts a bitmap back into the pool; surplus bitmaps are released.
    /// </summary>
    internal void Release(PooledBitmapFrame frame)
    {
        if (_free.Count >= PoolSize)
        {
            frame.Bitmap.Recycle();
            return;
        }

        _free.Enqueue(frame);
    }

    /// <summary>
    /// A pooled bitmap of exactly this size, or a new one.
    /// </summary>
    private PooledBitmapFrame RentBitmap(int width, int height)
    {
        while (_free.TryDequeue(out var candidate))
        {
            if (candidate.Bitmap.Width == width && candidate.Bitmap.Height == height)
            {
                candidate.MarkInUse();
                return candidate;
            }

            // The stream changed its size: bitmaps of the old size are of no use any more.
            candidate.Bitmap.Recycle();
        }

        var bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!)!;
        // A JPEG picture is opaque; the canvas can copy it without blending.
        bitmap.HasAlpha = false;
        var frame = new PooledBitmapFrame(this, bitmap);
        frame.MarkInUse();
        return frame;
    }

    /// <summary>
    /// The NDK functions that give native code access to the pixels of an Android bitmap.
    /// </summary>
    private static class NativeMethods
    {
        [DllImport("jnigraphics")]
        internal static extern int AndroidBitmap_lockPixels(IntPtr env, IntPtr bitmap, out IntPtr pixels);

        [DllImport("jnigraphics")]
        internal static extern int AndroidBitmap_unlockPixels(IntPtr env, IntPtr bitmap);
    }
}
