// Tests of the QR image: PNG structure, decodability with a ZXing reader, determinism and the too-large fallback.
#pragma warning disable xUnit1051 // everything runs against in-memory fakes
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Qr;
using FluentAssertions;
using Xunit;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace BrickController2.Tests.GitStorage;

public class QrImageTests
{
    private readonly QrImageService _service = new();

    /// <summary>One parsed PNG: header fields plus the decompressed scanlines.</summary>
    private sealed record Png(int Width, int Height, byte BitDepth, byte ColorType, string[] ChunkTypes, byte[] Raw);

    // Parses the PNG strictly: signature, every chunk CRC, chunk order, then inflates the IDAT data.
    private static Png Parse(byte[] bytes)
    {
        bytes.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
        var position = 8;
        var types = new System.Collections.Generic.List<string>();
        var idat = new MemoryStream();
        int width = 0, height = 0;
        byte depth = 0, color = 0;
        while (position < bytes.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position));
            var type = Encoding.ASCII.GetString(bytes, position + 4, 4);
            var body = bytes.AsSpan(position + 4, 4 + length).ToArray();
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position + 8 + length)).Should().Be(PngWriter.Crc32(body), "CRC of " + type);
            types.Add(type);
            if (type == "IHDR")
            {
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position + 8));
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position + 12));
                depth = bytes[position + 16];
                color = bytes[position + 17];
            }
            else if (type == "IDAT")
            {
                idat.Write(bytes, position + 8, length);
            }

            position += 12 + length;
        }

        idat.Position = 0;
        using var inflated = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        {
            zlib.CopyTo(inflated);
        }

        return new Png(width, height, depth, color, types.ToArray(), inflated.ToArray());
    }

    // Reads the image back into a luminance array (black = 0, white = 255) and lets ZXing decode it.
    private static string? Decode(byte[] bytes)
    {
        var png = Parse(bytes);
        var rowBytes = (png.Width + 7) / 8;
        var pixels = new byte[png.Width * png.Height];
        for (var y = 0; y < png.Height; y++)
        {
            png.Raw[y * (rowBytes + 1)].Should().Be(0, "filter type none");
            for (var x = 0; x < png.Width; x++)
            {
                var white = (png.Raw[(y * (rowBytes + 1)) + 1 + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                pixels[(y * png.Width) + x] = white ? (byte)255 : (byte)0;
            }
        }

        var source = new RGBLuminanceSource(pixels, png.Width, png.Height, RGBLuminanceSource.BitmapFormat.Gray8);
        return new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(source)))?.Text;
    }

    private static string RandomText(int length, int seed)
    {
        var random = new Random(seed);
        var bytes = new byte[length * 3 / 4];
        random.NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    [Fact]
    public async Task Png_has_the_expected_structure()
    {
        _service.TryCreate("hello", out var png).Should().BeTrue();

        var parsed = Parse(png!);

        parsed.ChunkTypes.Should().Equal("IHDR", "IDAT", "IEND");
        (parsed.BitDepth, parsed.ColorType).Should().Be(((byte)1, (byte)0));
        parsed.Width.Should().Be(parsed.Height);
        // version 1 = 21 modules + 2 * 4 quiet zone, 8 pixels each
        parsed.Width.Should().Be((21 + 8) * QrImageService.PixelsPerModule);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Real_share_text_of_a_creation_round_trips_through_the_reader()
    {
        var rig = new GitStorageRig();
        var creation = await rig.AddCreationAsync("Truck");
        var payload = await rig.Serializer.ShareTextAsync(creation);

        _service.TryCreate(payload, out var png).Should().BeTrue();

        Decode(png!).Should().Be(payload);
    }

    [Fact]
    public void A_two_kilobyte_payload_round_trips()
    {
        var payload = RandomText(2000, 1);

        _service.TryCreate(payload, out var png).Should().BeTrue();

        Decode(png!).Should().Be(payload);
    }

    [Fact]
    public void Same_payload_gives_identical_bytes()
    {
        _service.TryCreate("H4sIAAAAAAAA/same", out var first);
        _service.TryCreate("H4sIAAAAAAAA/same", out var second);

        first.Should().Equal(second);
    }

    [Fact]
    public void A_payload_beyond_the_weaker_level_falls_back_without_throwing()
    {
        // fits version 40-L (2953 bytes) but not 40-M (2331 bytes)
        var payload = RandomText(2700, 2);

        _service.TryCreate(payload, out var png).Should().BeTrue();

        Decode(png!).Should().Be(payload);
    }

    [Fact]
    public void A_four_kilobyte_payload_is_refused_without_an_exception()
    {
        _service.TryCreate(RandomText(4000, 3), out var png).Should().BeFalse();

        png.Should().BeNull();
    }

    [Theory]
    [InlineData("bc2/creations/Truck.bc2c.json", "bc2/creations/Truck.qr.png")]
    [InlineData("bc2/sequences/Wave 2.bc2s.json", "bc2/sequences/Wave 2.qr.png")]
    [InlineData("bc2/creations/a.b.c.bc2c.json", "bc2/creations/a.b.c.qr.png")]
    public void Qr_path_sits_next_to_the_item_and_is_never_an_item(string itemPath, string expected)
    {
        var qr = RepoLayout.QrPathFor(itemPath);

        qr.Should().Be(expected);
        RepoLayout.TryParseItemPath(qr!, out _, out _).Should().BeFalse();
        RepoLayout.GuardWritePath(qr!);
    }

    [Fact]
    public void Qr_path_of_something_that_is_not_an_item_is_null()
    {
        RepoLayout.QrPathFor("bc2/bc2.json").Should().BeNull();
        RepoLayout.QrPathFor("README.md").Should().BeNull();
    }
}
