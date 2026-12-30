// Keeps the native control of the camera picture out of keyboard and gamepad focus on WinUI.
using BrickController2.CameraView.UI;
using Microsoft.Maui;
using Microsoft.Maui.Handlers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace BrickController2.Windows.PlatformServices.CameraView;

/// <summary>
/// WinUI moves the focus with the arrow keys / D-pad (XY navigation) and lets A / B act on the focused control. The
/// camera panel must never take part in that: the page keeps all keyboard and gamepad input.
/// </summary>
public static class CameraSurfaceFocus
{
    /// <summary>
    /// Adds a mapping to the graphics view handler that switches focus off for every <see cref="CameraSurface"/>.
    /// Call once while the handlers are configured.
    /// </summary>
    public static void Apply()
    {
        GraphicsViewHandler.Mapper.AppendToMapping("CameraSurfaceNoFocus", (handler, view) =>
        {
            if (view is CameraSurface && handler.PlatformView is FrameworkElement element)
            {
                element.IsTabStop = false;
                element.AllowFocusOnInteraction = false;
                element.IsHitTestVisible = false;
                element.XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Disabled;
            }
        });
    }
}
