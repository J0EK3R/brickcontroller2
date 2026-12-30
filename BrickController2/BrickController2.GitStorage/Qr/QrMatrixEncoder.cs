// Turns text into a QR module matrix with the ZXing encoder that is already part of the app (no extra package).
using System.Collections.Generic;
using System.Linq;
using ZXing;
using ZXing.QrCode.Internal;

namespace BrickController2.GitStorage.Qr;

/// <summary>
/// Encodes text as QR modules. The matrix includes the quiet zone, so a renderer can draw it 1:1 on white.
/// </summary>
internal static class QrMatrixEncoder
{
    /// <summary>
    /// Width of the white border around the code in modules (the QR specification requires at least four).
    /// </summary>
    public const int QuietZone = 4;

    /// <summary>
    /// Encodes the text. Pure ASCII text gets no character set hint (a hint makes ZXing add an ECI segment,
    /// which some scanners reject).
    /// </summary>
    /// <param name="text">The text to encode (UTF-8).</param>
    /// <param name="level">Error correction level.</param>
    /// <returns>Square matrix, <c>true</c> = dark module, including the quiet zone.</returns>
    /// <exception cref="ZXing.WriterException">The text does not fit into a QR code of the given level.</exception>
    public static bool[,] Encode(string text, ErrorCorrectionLevel level)
    {
        var hints = new Dictionary<EncodeHintType, object>();
        if (text.Any(c => c > 127))
        {
            hints[EncodeHintType.CHARACTER_SET] = "UTF-8";
        }

        var modules = Encoder.encode(text, level, hints).Matrix;
        var size = modules.Width + (2 * QuietZone);
        var result = new bool[size, size]; // all false = white, so the border stays white
        for (var y = 0; y < modules.Height; y++)
        {
            for (var x = 0; x < modules.Width; x++)
            {
                result[x + QuietZone, y + QuietZone] = modules[x, y] == 1;
            }
        }

        return result;
    }
}
