// Minimal PNG encoder for black/white images: 1-bit grayscale, no metadata, so the same matrix gives the same bytes.
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace BrickController2.GitStorage.Qr;

/// <summary>
/// Writes a module matrix as a 1-bit grayscale PNG using only the base class library (works on every platform
/// BC2 runs on, no image API needed). Chunks: IHDR, one IDAT, IEND.
/// </summary>
internal static class PngWriter
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    // CRC-32 lookup table (polynomial 0xEDB88320), built once
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>
    /// Encodes the matrix; every module becomes a <paramref name="scale"/> x <paramref name="scale"/> pixel square.
    /// </summary>
    /// <param name="matrix">Square matrix, <c>true</c> = black.</param>
    /// <param name="scale">Pixels per module.</param>
    /// <returns>The PNG file.</returns>
    public static byte[] Encode(bool[,] matrix, int scale)
    {
        var modules = matrix.GetLength(0);
        var pixels = modules * scale;
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0), (uint)pixels); // width
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)pixels); // height
        header[8] = 1; // bit depth
        header[9] = 0; // colour type: grayscale (0 = black, 1 = white)
        // compression, filter and interlace stay 0

        using var output = new MemoryStream();
        output.Write(Signature);
        WriteChunk(output, "IHDR", header);
        WriteChunk(output, "IDAT", Compress(BuildRows(matrix, scale)));
        WriteChunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    // The raw image data: per pixel row one filter byte (0 = none) and the packed pixels (white = 1 bit).
    private static byte[] BuildRows(bool[,] matrix, int scale)
    {
        var modules = matrix.GetLength(0);
        var pixels = modules * scale;
        var rowBytes = (pixels + 7) / 8;
        var data = new byte[(rowBytes + 1) * pixels];
        for (var my = 0; my < modules; my++)
        {
            var offset = my * scale * (rowBytes + 1);
            for (var mx = 0; mx < modules; mx++)
            {
                if (matrix[mx, my])
                {
                    continue; // black stays 0
                }

                for (var px = mx * scale; px < (mx + 1) * scale; px++)
                {
                    data[offset + 1 + (px >> 3)] |= (byte)(0x80 >> (px & 7));
                }
            }

            // the other pixel rows of this module row are copies of the first one
            for (var repeat = 1; repeat < scale; repeat++)
            {
                Array.Copy(data, offset, data, offset + (repeat * (rowBytes + 1)), rowBytes + 1);
            }
        }

        return data;
    }

    // zlib stream (header + deflate + adler32) as required by the PNG format
    private static byte[] Compress(byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var zlib = new ZLibStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return buffer.ToArray();
    }

    // length, type, data, CRC over type + data
    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var lengthBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lengthBytes, (uint)data.Length);
        output.Write(lengthBytes);

        var body = new byte[4 + data.Length];
        for (var i = 0; i < 4; i++)
        {
            body[i] = (byte)type[i];
        }

        data.CopyTo(body, 4);
        output.Write(body);

        var crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, Crc32(body));
        output.Write(crcBytes);
    }

    /// <summary>
    /// CRC-32 as used by PNG.
    /// </summary>
    /// <param name="bytes">The data.</param>
    internal static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
