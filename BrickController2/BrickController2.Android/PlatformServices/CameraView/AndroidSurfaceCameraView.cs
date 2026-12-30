// Native Android SurfaceView that shows camera frames on its own compositor layer.
using System;
using System.Globalization;
using System.Threading;
using Android.Content;
using Android.Graphics;
using Android.Views;
using BrickController2.CameraView.Streaming;
using BrickController2.CameraView.UI;

namespace BrickController2.Droid.PlatformServices.CameraView;

/// <summary>
/// Draws the frames of a <see cref="StreamPlayer"/> on a <see cref="SurfaceView"/>. The surface buffer has the size of
/// the picture and the compositor scales it to the view, so a frame is a plain copy and the rest of the window is not
/// redrawn. Drawing happens on the decoder thread; there is no UI thread hop per frame. The newest bitmap is kept until
/// the next one replaced it, so the stale overlay can be drawn over the last picture.
/// </summary>
public sealed class AndroidSurfaceCameraView : SurfaceView, ISurfaceHolderCallback
{
    private const int TickMs = 250;

    private readonly StreamPlayer _player;
    private readonly CameraOverlayTexts _texts;
    private readonly object _drawLock = new();
    private readonly Paint _dimPaint = new() { Color = Color.Argb(160, 0, 0, 0) };
    private readonly Paint _framePaint = new() { Color = Color.Red };
    private readonly Paint _signalPaint = new(PaintFlags.AntiAlias) { Color = Color.Red, TextAlign = Paint.Align.Center };
    private PooledBitmapFrame? _current;
    private bool _surfaceReady;
    private bool _attached;
    private StreamState _drawnState = StreamState.Lost;
    private int _pictureWidth = 640;
    private int _pictureHeight = 480;
    private Timer? _timer;

    /// <summary>
    /// Creates the view; frames are only received while it is attached to a window.
    /// </summary>
    public AndroidSurfaceCameraView(Context context, StreamPlayer player, CameraOverlayTexts texts)
        : base(context)
    {
        _player = player;
        _texts = texts;
        _framePaint.SetStyle(Paint.Style.Stroke);
        // The buffer has the size of the picture from the start (the compositor scales it to the view).
        Holder!.SetFixedSize(_pictureWidth, _pictureHeight);
        Holder.AddCallback(this);
    }

    /// <inheritdoc />
    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        lock (_drawLock)
        {
            _attached = true;
        }

        _player.FrameDecoded += OnFrameDecoded;
        _timer = new Timer(_ => OnTick(), null, TickMs, TickMs);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromWindow()
    {
        _player.FrameDecoded -= OnFrameDecoded;
        _timer?.Dispose();
        lock (_drawLock)
        {
            // A frame that is still in flight finds the view detached and is released by OnFrameDecoded.
            _attached = false;
            _current?.Dispose();
            _current = null;
        }

        base.OnDetachedFromWindow();
    }

    /// <summary>
    /// Takes the largest size of the picture's shape that fits the offered space.
    /// </summary>
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        var maxWidth = MeasureSpec.GetSize(widthMeasureSpec);
        var maxHeight = MeasureSpec.GetSize(heightMeasureSpec);
        var scale = Math.Min((float)maxWidth / _pictureWidth, (float)maxHeight / _pictureHeight);
        SetMeasuredDimension((int)(_pictureWidth * scale), (int)(_pictureHeight * scale));
    }

    /// <inheritdoc />
    public void SurfaceCreated(ISurfaceHolder holder)
    {
        lock (_drawLock)
        {
            _surfaceReady = true;
            SafeDraw();
        }
    }

    /// <inheritdoc />
    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
    {
        lock (_drawLock)
        {
            SafeDraw();
        }
    }

    /// <inheritdoc />
    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        lock (_drawLock)
        {
            _surfaceReady = false;
        }
    }

    /// <summary>
    /// Decoder thread: keep the frame as the current picture and draw it.
    /// </summary>
    private void OnFrameDecoded(IDecodedFrame frame)
    {
        if (frame is not PooledBitmapFrame bitmapFrame)
        {
            frame.Dispose();
            return;
        }

        lock (_drawLock)
        {
            if (!_attached)
            {
                // Detached while the frame was on its way: give the bitmap back to the pool.
                bitmapFrame.Dispose();
                return;
            }

            _current?.Dispose();
            _current = bitmapFrame;
            if (bitmapFrame.Width != _pictureWidth || bitmapFrame.Height != _pictureHeight)
            {
                _pictureWidth = bitmapFrame.Width;
                _pictureHeight = bitmapFrame.Height;
                // View methods belong to the UI thread; this happens once per size change.
                Post(() =>
                {
                    Holder!.SetFixedSize(_pictureWidth, _pictureHeight);
                    RequestLayout();
                });
            }

            SafeDraw();
        }
    }

    /// <summary>
    /// Timer thread: redraw only when the freshness state changed.
    /// </summary>
    private void OnTick()
    {
        if (_player.Health.Evaluate() == _drawnState)
        {
            return;
        }

        lock (_drawLock)
        {
            SafeDraw();
        }
    }

    /// <summary>
    /// Draws, and survives a failing surface: the exception of a timer or decoder thread would end the process, so the
    /// picture is dropped instead (a black view is safe, an old picture is not). The caller holds the draw lock.
    /// </summary>
    private void SafeDraw()
    {
        try
        {
            Draw();
        }
        catch (Exception)
        {
            _current?.Dispose();
            _current = null;
        }
    }

    /// <summary>
    /// Locks the surface, draws picture and overlay, posts the buffer. The caller holds the draw lock.
    /// </summary>
    private void Draw()
    {
        if (!_surfaceReady)
        {
            return;
        }

        var canvas = Holder!.LockCanvas();
        if (canvas is null)
        {
            return;
        }

        var state = _player.Health.Evaluate();
        _drawnState = state;
        if (state is StreamState.Lost or StreamState.Connecting)
        {
            // The last picture must not survive an outage: it could come back as "live" with the next recovery.
            _current?.Dispose();
            _current = null;
        }

        try
        {
            if (_current is not null && state is StreamState.Live or StreamState.Stale)
            {
                // The picture covers the whole surface, so no clearing is needed.
                canvas.DrawBitmap(_current.Bitmap, 0, 0, null);
            }
            else
            {
                canvas.DrawColor(Color.Black);
            }

            DrawOverlay(canvas, state);
        }
        finally
        {
            Holder.UnlockCanvasAndPost(canvas);
        }
    }

    private void DrawOverlay(Canvas canvas, StreamState state)
    {
        // Sizes are relative to the canvas, which is as large as the picture.
        var w = canvas.Width;
        var h = canvas.Height;
        _signalPaint.TextSize = w / 14f;
        _framePaint.StrokeWidth = w / 60f;
        switch (state)
        {
            case StreamState.Live:
                break;
            case StreamState.Stale:
                canvas.DrawRect(0, 0, w, h, _dimPaint);
                canvas.DrawRect(w / 120f, w / 120f, w - (w / 120f), h - (w / 120f), _framePaint);
                var age = _player.Health.FrameAge;
                canvas.DrawText(string.Create(CultureInfo.InvariantCulture, $"{_texts.NoSignal} {age?.TotalSeconds:F1} s"), w / 2f, h / 2f, _signalPaint);
                break;
            case StreamState.Lost:
                canvas.DrawText(_texts.NoSignal, w / 2f, h / 2f, _signalPaint);
                break;
            default:
                canvas.DrawText(_texts.Connecting, w / 2f, h / 2f, _signalPaint);
                break;
        }
    }
}
