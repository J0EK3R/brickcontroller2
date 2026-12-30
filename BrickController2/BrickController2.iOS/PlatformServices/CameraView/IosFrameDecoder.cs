// iOS implementation of IFrameDecoder: the Maui.Graphics platform image decodes the JPEG (UIImage).
using System;
using System.IO;
using BrickController2.CameraView.Streaming;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Graphics.Platform;

namespace BrickController2.iOS.PlatformServices.CameraView;

/// <summary>
/// Decodes JPEG frames with <see cref="PlatformImage"/>. Not compiled or run by the team (no macOS / iOS device).
/// </summary>
public sealed class IosFrameDecoder : IFrameDecoder
{
    /// <inheritdoc />
    public IDecodedFrame? Decode(ReadOnlyMemory<byte> jpeg)
    {
        using var stream = new MemoryStream(jpeg.ToArray(), writable: false);
        return PlatformImage.FromStream(stream) is { } image ? new MauiDecodedFrame(image) : null;
    }
}
