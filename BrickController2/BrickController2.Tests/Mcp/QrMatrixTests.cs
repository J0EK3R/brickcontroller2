// Tests of the QR matrix: size, quiet zone, round trip through a decoder, SVG shape.
using System;
using BrickController2.McpServer.Access;
using FluentAssertions;
using Xunit;
using ZXing;

namespace BrickController2.Tests.Mcp;

public class QrMatrixTests
{
    private const string Sample = "{\"mcpServers\":{\"bc2\":{\"type\":\"http\",\"url\":\"http://192.168.0.5:8765/mcp\",\"headers\":{\"Authorization\":\"Bearer dummy-token\"}}}}";

    [Fact]
    public void Encode_IsSquare_WithWhiteQuietZone()
    {
        var matrix = QrMatrix.Encode(Sample);

        var size = matrix.GetLength(0);
        matrix.GetLength(1).Should().Be(size);
        (size - (2 * QrMatrix.QuietZone)).Should().BeInRange(21, 177).And.Match(n => (n - 17) % 4 == 0); // valid QR version
        for (var i = 0; i < size; i++)
        {
            for (var q = 0; q < QrMatrix.QuietZone; q++)
            {
                matrix[q, i].Should().BeFalse();
                matrix[size - 1 - q, i].Should().BeFalse();
                matrix[i, q].Should().BeFalse();
                matrix[i, size - 1 - q].Should().BeFalse();
            }
        }
    }

    [Fact]
    public void Encode_HasDarkFinderPatternCorners()
    {
        var matrix = QrMatrix.Encode(Sample);
        var size = matrix.GetLength(0);
        var q = QrMatrix.QuietZone;

        matrix[q, q].Should().BeTrue();
        matrix[size - 1 - q, q].Should().BeTrue();
        matrix[q, size - 1 - q].Should().BeTrue();
    }

    [Fact]
    public void Encode_AsciiPayload_HasNoEciSegment()
    {
        // without a character set hint ZXing writes no ECI segment; the matrix must equal the plain encoder output
        var plain = ZXing.QrCode.Internal.Encoder.encode(Sample, ZXing.QrCode.Internal.ErrorCorrectionLevel.M, null).Matrix;
        var matrix = QrMatrix.Encode(Sample);

        for (var y = 0; y < plain.Height; y++)
        {
            for (var x = 0; x < plain.Width; x++)
            {
                matrix[x + QrMatrix.QuietZone, y + QrMatrix.QuietZone].Should().Be(plain[x, y] == 1);
            }
        }
    }

    [Theory]
    [InlineData(Sample)]
    [InlineData("tok\"en\\with\u00e4\u20ac")]
    public void Encode_RoundTrip_DecodesToTheSameText(string text)
    {
        var matrix = QrMatrix.Encode(text);

        Decode(matrix, scale: 4).Should().Be(text);
    }

    [Fact]
    public void ToSvg_ContainsOnlyShapes_NoText()
    {
        var svg = QrMatrix.ToSvg(QrMatrix.Encode(Sample));

        svg.Should().StartWith("<svg ").And.EndWith("</svg>");
        svg.Should().Contain("<path").And.Contain("viewBox=\"0 0 ");
        svg.Should().NotContain("<text").And.NotContain("<script").And.NotContain("dummy-token");
    }

    /// <summary>
    /// Draws the matrix as a gray image (scaled by <paramref name="scale"/>) and decodes it with the ZXing QR reader.
    /// </summary>
    private static string? Decode(bool[,] matrix, int scale)
    {
        var modules = matrix.GetLength(0);
        var size = modules * scale;
        var gray = new byte[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                gray[(y * size) + x] = matrix[x / scale, y / scale] ? (byte)0 : (byte)255;
            }
        }

        var source = new RGBLuminanceSource(gray, size, size, RGBLuminanceSource.BitmapFormat.Gray8);
        var reader = new BarcodeReaderGeneric { Options = { PureBarcode = true, CharacterSet = "UTF-8" } };
        return reader.Decode(source)?.Text;
    }
}
