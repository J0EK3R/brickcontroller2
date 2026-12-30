// Creates the share QR image of an item (PNG bytes) for the repository; pure, no UI and no platform API.
using System;
using ZXing;
using ZXing.QrCode.Internal;

namespace BrickController2.GitStorage.Qr;

/// <summary>
/// Turns the share text of an item into a PNG: QR code with error correction M (falls back to L for big payloads),
/// four modules quiet zone, <see cref="PixelsPerModule"/> pixels per module.
/// </summary>
public sealed class QrImageService
{
    /// <summary>
    /// Pixels per QR module: easy to scan from a screen or a print, a typical file stays a few kilobytes.
    /// </summary>
    public const int PixelsPerModule = 8;

    /// <summary>
    /// Creates the image.
    /// </summary>
    /// <param name="payload">The share text, exactly what the share page encodes.</param>
    /// <param name="png">The PNG file, or null when the payload does not fit into a QR code.</param>
    /// <returns>True when an image was created; never throws for a too large payload.</returns>
    public bool TryCreate(string payload, out byte[]? png)
    {
        png = null;
        foreach (var level in new[] { ErrorCorrectionLevel.M, ErrorCorrectionLevel.L })
        {
            try
            {
                png = PngWriter.Encode(QrMatrixEncoder.Encode(payload, level), PixelsPerModule);
                return true;
            }
            catch (WriterException)
            {
                // too much data for this level: try the next, weaker one
            }
        }

        return false;
    }
}
