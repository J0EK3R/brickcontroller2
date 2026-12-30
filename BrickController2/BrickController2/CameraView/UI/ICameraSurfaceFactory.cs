// Creates the drawing surface of a camera picture; a platform can register a faster native implementation.
using BrickController2.CameraView.Streaming;
using Microsoft.Maui.Controls;

namespace BrickController2.CameraView.UI;

/// <summary>
/// The words a surface writes over the picture while the stream is not live (already translated).
/// </summary>
/// <param name="NoSignal">Shown when the picture is stale or lost (followed by the age in seconds when stale).</param>
/// <param name="Connecting">Shown while waiting for the first frame.</param>
public sealed record CameraOverlayTexts(string NoSignal, string Connecting);

/// <summary>
/// Creates the view that shows the frames of a <see cref="StreamPlayer"/>.
/// The shared default draws with Microsoft.Maui.Graphics; Android registers a native view instead.
/// </summary>
public interface ICameraSurfaceFactory
{
    /// <summary>
    /// Creates a surface that is subscribed to the player while it is part of a window.
    /// </summary>
    /// <param name="player">The stream to show.</param>
    /// <param name="texts">Words for the not-live states.</param>
    View Create(StreamPlayer player, CameraOverlayTexts texts);
}

/// <summary>
/// Default factory: a <see cref="CameraSurface"/> (GraphicsView) that works on every platform.
/// </summary>
public sealed class GraphicsCameraSurfaceFactory : ICameraSurfaceFactory
{
    /// <inheritdoc />
    public View Create(StreamPlayer player, CameraOverlayTexts texts) => new CameraSurface(player, texts);
}
