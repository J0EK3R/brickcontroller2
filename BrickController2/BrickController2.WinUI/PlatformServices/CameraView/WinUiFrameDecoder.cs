// Windows implementation of IFrameDecoder: the Win2D image loader of Maui.Graphics decodes the JPEG.
using System;
using System.IO;
using BrickController2.CameraView.Streaming;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Graphics.Win2D;

namespace BrickController2.Windows.PlatformServices.CameraView;

/// <summary>
/// Decodes JPEG frames with the Win2D image loading service. Not compiled by the team on Linux (needs Visual Studio).
/// </summary>
public sealed class WinUiFrameDecoder : IFrameDecoder
{
    private readonly W2DImageLoadingService _loader = new();

    /// <inheritdoc />
    public IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg)
    {
        using var stream = new MemoryStream(jpeg.ToArray(), writable: false);
        return _loader.FromStream(stream) is { } image ? new MauiDecodedFrame(image) : null;
    }
}
