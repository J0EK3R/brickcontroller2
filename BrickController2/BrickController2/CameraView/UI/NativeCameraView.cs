// Cross-platform placeholder of a natively drawn camera picture; the platform project supplies the handler.
using BrickController2.CameraView.Streaming;
using Microsoft.Maui.Controls;

namespace BrickController2.CameraView.UI;

/// <summary>
/// A MAUI view without drawing code of its own: the platform handler (Android) creates a native view that shows the
/// frames of <see cref="Player"/> and the stale / lost overlay.
/// </summary>
public sealed class NativeCameraView(StreamPlayer player, CameraOverlayTexts texts) : View
{
    /// <summary>
    /// The stream to show.
    /// </summary>
    public StreamPlayer Player { get; } = player;

    /// <summary>
    /// Words for the not-live states.
    /// </summary>
    public CameraOverlayTexts Texts { get; } = texts;
}
