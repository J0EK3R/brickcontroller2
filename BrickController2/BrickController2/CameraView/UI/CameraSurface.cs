// Drawing surface of a camera picture: shows the newest decoded frame and the freshness overlay.
using System;
using System.Globalization;
using System.Threading;
using BrickController2.CameraView.Streaming;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Graphics;

namespace BrickController2.CameraView.UI;

/// <summary>
/// A <see cref="GraphicsView"/> that draws the frames of a <see cref="StreamPlayer"/>.
/// Decoded frames arrive on a background thread and wait in a single pending slot (a newer image replaces an
/// undrawn older one), so the UI thread never works through a backlog. A stale or lost stream is never shown as a
/// normal picture: stale = dimmed with a red frame, lost = no picture at all.
/// </summary>
public sealed class CameraSurface : GraphicsView, IDrawable
{
    private readonly StreamPlayer _player;
    private readonly CameraOverlayTexts _texts;
    private IDecodedFrame? _pending;
    private IDecodedFrame? _current;
    private int _invalidateQueued;
    private int _following;
    private IDispatcherTimer? _timer;

    /// <summary>
    /// Creates the surface; it follows the player only while it is part of a window.
    /// </summary>
    /// <param name="player">The stream to show.</param>
    /// <param name="texts">Words for the not-live states.</param>
    public CameraSurface(StreamPlayer player, CameraOverlayTexts texts)
    {
        _player = player;
        _texts = texts;
        Drawable = this;
        HandlerChanged += (_, _) => FollowHandler();
    }

    /// <summary>
    /// Draws the picture and the overlay (UI thread).
    /// </summary>
    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var pending = Interlocked.Exchange(ref _pending, null);
        if (pending is not null)
        {
            _current?.Dispose();
            _current = pending;
        }

        var state = _player.Health.Evaluate();
        if (state is StreamState.Lost or StreamState.Connecting)
        {
            // The last picture must not survive an outage: it could come back as "live" with the next recovery.
            _current?.Dispose();
            _current = null;
        }

        canvas.FillColor = Colors.Black;
        canvas.FillRectangle(dirtyRect);

        if (_current is MauiDecodedFrame decoded && state is StreamState.Live or StreamState.Stale)
        {
            DrawFitted(canvas, decoded.Image, dirtyRect);
        }

        DrawOverlay(canvas, dirtyRect, state);
    }

    private static void DrawFitted(ICanvas canvas, IImage image, RectF area)
    {
        // Keep the aspect ratio, centre the picture.
        var scale = Math.Min(area.Width / image.Width, area.Height / image.Height);
        var w = image.Width * scale;
        var h = image.Height * scale;
        canvas.DrawImage(image, area.X + ((area.Width - w) / 2), area.Y + ((area.Height - h) / 2), w, h);
    }

    private void DrawOverlay(ICanvas canvas, RectF area, StreamState state)
    {
        var age = _player.Health.FrameAge;
        switch (state)
        {
            case StreamState.Live:
                break;
            case StreamState.Stale:
                canvas.FillColor = Color.FromRgba(0, 0, 0, 160);
                canvas.FillRectangle(area);
                canvas.StrokeColor = Colors.Red;
                canvas.StrokeSize = 8;
                canvas.DrawRectangle(area);
                DrawCentered(canvas, area, string.Create(CultureInfo.InvariantCulture, $"{_texts.NoSignal} {age?.TotalSeconds:F1} s"));
                break;
            case StreamState.Lost:
                DrawCentered(canvas, area, _texts.NoSignal);
                break;
            default:
                DrawCentered(canvas, area, _texts.Connecting);
                break;
        }
    }

    private static void DrawCentered(ICanvas canvas, RectF area, string text)
    {
        canvas.FontColor = Colors.Red;
        canvas.FontSize = 28;
        canvas.DrawString(text, area, HorizontalAlignment.Center, VerticalAlignment.Center);
    }

    /// <summary>
    /// Background thread: park the frame and ask the UI thread to redraw (once, however many frames arrive).
    /// </summary>
    private void OnFrameDecoded(IDecodedFrame frame)
    {
        if (Volatile.Read(ref _following) == 0)
        {
            // Detached while the frame was on its way: nobody will draw it.
            frame.Dispose();
            return;
        }

        // A newer image replaces an undrawn older one.
        Interlocked.Exchange(ref _pending, frame)?.Dispose();

        if (Interlocked.Exchange(ref _invalidateQueued, 1) == 0)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                Interlocked.Exchange(ref _invalidateQueued, 0);
                Invalidate();
            });
        }
    }

    /// <summary>
    /// Follows the player while a handler exists; a 4 Hz refresh keeps the stale / lost overlay up to date while no
    /// frames arrive. Without a handler the subscription and the frames still held are released.
    /// </summary>
    private void FollowHandler()
    {
        _player.FrameDecoded -= OnFrameDecoded;
        Volatile.Write(ref _following, Handler is null ? 0 : 1);
        if (Handler is null)
        {
            _timer?.Stop();
            Interlocked.Exchange(ref _pending, null)?.Dispose();
            _current?.Dispose();
            _current = null;
            return;
        }

        _player.FrameDecoded += OnFrameDecoded;
        _timer ??= Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick -= OnTimerTick;
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    private void OnTimerTick(object? sender, EventArgs e) => Invalidate();
}
