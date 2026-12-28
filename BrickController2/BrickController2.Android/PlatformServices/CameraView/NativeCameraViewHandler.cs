// MAUI handler that shows a NativeCameraView as the native AndroidCameraSurface.
using BrickController2.CameraView.Streaming;
using BrickController2.CameraView.UI;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Handlers;

namespace BrickController2.Droid.PlatformServices.CameraView;

/// <summary>
/// Creates the native SurfaceView for a <see cref="NativeCameraView"/>; there is nothing to map besides the base view.
/// </summary>
public sealed class NativeCameraViewHandler : ViewHandler<NativeCameraView, AndroidSurfaceCameraView>
{
    /// <summary>
    /// Creates the handler with the standard view property mapper.
    /// </summary>
    public NativeCameraViewHandler()
        : base(ViewHandler.ViewMapper)
    {
    }

    /// <inheritdoc />
    protected override AndroidSurfaceCameraView CreatePlatformView() =>
        new(Context, VirtualView.Player, VirtualView.Texts);
}

/// <summary>
/// Android surface factory: the native view instead of the GraphicsView.
/// </summary>
public sealed class AndroidCameraSurfaceFactory : ICameraSurfaceFactory
{
    /// <inheritdoc />
    public View Create(StreamPlayer player, CameraOverlayTexts texts) =>
        new NativeCameraView(player, texts)
        {
            // A SurfaceView is stretched to its bounds, so the layout must give it exactly the picture's shape.
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        };
}
