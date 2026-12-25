// Turns text into a QR module matrix (ZXing encoder, already part of the app) and into an SVG for web hosts.
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ZXing;
using ZXing.QrCode.Internal;

namespace BrickController2.McpServer.Access;

/// <summary>
/// QR code encoding helpers. The matrix includes the quiet zone, so every renderer can draw it 1:1 on a white
/// background without adding a border of its own.
/// </summary>
public static class QrMatrix
{
    /// <summary>
    /// Width of the white border around the code in modules (the QR specification requires at least four).
    /// </summary>
    public const int QuietZone = 4;

    /// <summary>
    /// Encodes the text with error correction level M (enough for a phone camera, keeps the code small). Pure ASCII text is encoded without an ECI segment.
    /// </summary>
    /// <param name="text">The text to encode (UTF-8).</param>
    /// <returns>Square matrix, <c>true</c> = dark module, including the quiet zone.</returns>
    public static bool[,] Encode(string text)
    {
        // ASCII needs no character set hint; with the hint ZXing adds an ECI segment, which some scanners reject.
        var hints = new Dictionary<EncodeHintType, object>();
        if (text.Any(c => c > 127))
        {
            hints[EncodeHintType.CHARACTER_SET] = "UTF-8";
        }

        var code = ZXing.QrCode.Internal.Encoder.encode(text, ErrorCorrectionLevel.M, hints);
        var modules = code.Matrix;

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

    /// <summary>
    /// Renders the matrix as an SVG document: a white square and one path of dark rectangles. It contains only
    /// integers and fixed element names, never text from the caller, so it can be inserted into a page as markup.
    /// </summary>
    /// <param name="matrix">Matrix from <see cref="Encode"/>.</param>
    /// <returns>The SVG markup.</returns>
    public static string ToSvg(bool[,] matrix)
    {
        var size = matrix.GetLength(0);
        var path = new StringBuilder();
        for (var y = 0; y < size; y++)
        {
            AppendRowRuns(path, matrix, y, size);
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {size} {size}\" shape-rendering=\"crispEdges\" role=\"img\" aria-label=\"QR code\">" +
            $"<rect width=\"{size}\" height=\"{size}\" fill=\"#fff\"/><path fill=\"#000\" d=\"{path}\"/></svg>");
    }

    /// <summary>
    /// Appends one rectangle per run of dark modules in a row.
    /// </summary>
    private static void AppendRowRuns(StringBuilder path, bool[,] matrix, int y, int size)
    {
        var x = 0;
        while (x < size)
        {
            if (!matrix[x, y])
            {
                x++;
                continue;
            }

            var start = x;
            while (x < size && matrix[x, y])
            {
                x++;
            }

            path.Append(CultureInfo.InvariantCulture, $"M{start} {y}h{x - start}v1h-{x - start}z");
        }
    }
}
