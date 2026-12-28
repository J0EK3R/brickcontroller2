// Unit tests of MjpegFrameParser: part headers, boundaries, split reads, garbage, limits and truncated streams.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Streaming;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="MjpegFrameParser"/>.
/// </summary>
public class MjpegFrameParserTests
{
    /// <summary>
    /// Builds a fake JPEG: start marker, a body of the given size and the end marker.
    /// The body contains FF 00 pairs (stuffing) but no FF D9 unless <paramref name="innerEndMarker"/> is set.
    /// </summary>
    internal static byte[] FakeJpeg(int bodySize, byte fill = 0x11, bool innerEndMarker = false)
    {
        var jpeg = new byte[bodySize + 4];
        jpeg[0] = 0xFF;
        jpeg[1] = 0xD8;
        for (var i = 0; i < bodySize; i++)
        {
            jpeg[2 + i] = fill;
        }

        if (bodySize >= 4)
        {
            jpeg[4] = 0xFF;
            jpeg[5] = 0x00;
        }

        if (innerEndMarker && bodySize >= 10)
        {
            jpeg[8] = 0xFF;
            jpeg[9] = 0xD9;
        }

        jpeg[^2] = 0xFF;
        jpeg[^1] = 0xD9;
        return jpeg;
    }

    private static byte[] Part(byte[] jpeg, bool withLength, string boundary = "frame")
    {
        var header = new StringBuilder();
        header.Append("\r\n--").Append(boundary).Append("\r\nContent-Type: image/jpeg\r\n");
        if (withLength)
        {
            header.Append("Content-Length: ").Append(jpeg.Length).Append("\r\n");
        }

        header.Append("\r\n");
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(header.ToString()));
        ms.Write(jpeg);
        return ms.ToArray();
    }

    private static byte[] Join(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        foreach (var part in parts)
        {
            ms.Write(part);
        }

        return ms.ToArray();
    }

    private static async Task<List<byte[]>> ReadAllAsync(Stream stream, int maxFrame = MjpegFrameParser.DefaultMaxFrameBytes)
    {
        using var parser = new MjpegFrameParser(stream, maxFrame);
        var frames = new List<byte[]>();
        while (await parser.ReadFrameAsync(CancellationToken.None))
        {
            frames.Add(parser.Frame.ToArray());
        }

        return frames;
    }

    /// <summary>
    /// Stream that returns at most a fixed number of bytes per read.
    /// </summary>
    private sealed class ChunkedStream(byte[] data, int chunk) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, chunk), data.Length - _position);
            Array.Copy(data, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(Math.Min(buffer.Length, chunk), data.Length - _position);
            data.AsMemory(_position, n).CopyTo(buffer);
            _position += n;
            return ValueTask.FromResult(n);
        }
    }

    /// <summary>
    /// Frames with Content-Length are returned exactly, even when the body contains an end marker.
    /// </summary>
    [Fact]
    public async Task ContentLength_ReturnsExactFrames_EvenWithInnerEndMarker()
    {
        var a = FakeJpeg(200, innerEndMarker: true);
        var b = FakeJpeg(300, 0x22);
        var stream = new MemoryStream(Join(Part(a, true), Part(b, true)));

        var frames = await ReadAllAsync(stream);

        Assert.Equal(2, frames.Count);
        Assert.Equal(a, frames[0]);
        Assert.Equal(b, frames[1]);
    }

    /// <summary>
    /// Without Content-Length the frame ends at the JPEG end marker.
    /// </summary>
    [Fact]
    public async Task NoContentLength_ScansForEndMarker()
    {
        var a = FakeJpeg(500);
        var b = FakeJpeg(40, 0x33);
        var stream = new MemoryStream(Join(Part(a, false), Part(b, false)));

        var frames = await ReadAllAsync(stream);

        Assert.Equal([a, b], frames);
    }

    /// <summary>
    /// Bare concatenated JPEGs (no multipart headers at all) work as well.
    /// </summary>
    [Fact]
    public async Task BareConcatenatedJpegs_AreSplit()
    {
        var a = FakeJpeg(100);
        var b = FakeJpeg(120, 0x44);

        var frames = await ReadAllAsync(new MemoryStream(Join(a, b)));

        Assert.Equal([a, b], frames);
    }

    /// <summary>
    /// The result does not depend on how the stream chops the data, down to single bytes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(4096)]
    public async Task SplitReads_GiveSameFrames(int chunk)
    {
        var a = FakeJpeg(300, innerEndMarker: true);
        var b = FakeJpeg(64, 0x55);
        var data = Join(Part(a, true), Part(b, false), Part(a, true, "other"));

        var frames = await ReadAllAsync(new ChunkedStream(data, chunk));

        Assert.Equal([a, b, a], frames);
    }

    /// <summary>
    /// Text and binary garbage between the parts is skipped.
    /// </summary>
    [Fact]
    public async Task GarbageBetweenParts_IsSkipped()
    {
        var a = FakeJpeg(100);
        var b = FakeJpeg(100, 0x66);
        var garbage = new byte[] { 0x00, 0xFF, 0x01, 0xFF, 0xFF, 0x41, 0x42 };
        var data = Join(garbage, Part(a, true), garbage, Part(b, false), garbage);

        var frames = await ReadAllAsync(new ChunkedStream(data, 5));

        Assert.Equal([a, b], frames);
    }

    /// <summary>
    /// The case of the header name does not matter.
    /// </summary>
    [Fact]
    public async Task Headers_AreCaseInsensitive()
    {
        var a = FakeJpeg(80);
        var head = "--x\r\nCONTENT-length: 84\r\n\r\n";
        var data = Join(Encoding.ASCII.GetBytes(head), a);
        using var parser = new MjpegFrameParser(new MemoryStream(data));

        Assert.True(await parser.ReadFrameAsync(CancellationToken.None));

        Assert.Equal(a, parser.Frame.ToArray());
    }

    /// <summary>
    /// A frame larger than the limit aborts the parse, with and without Content-Length.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizeFrame_Throws(bool withLength)
    {
        var big = FakeJpeg(200_000);
        var stream = new ChunkedStream(Part(big, withLength), 10_000);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(stream, maxFrame: 50_000));
    }

    /// <summary>
    /// A frame cut off by the end of the stream is not returned, earlier frames are.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TruncatedLastFrame_IsDropped(bool withLength)
    {
        var a = FakeJpeg(100);
        var b = FakeJpeg(100, 0x77);
        var full = Join(Part(a, withLength), Part(b, withLength));
        var cut = full[..^10];

        var frames = await ReadAllAsync(new MemoryStream(cut));

        Assert.Equal([a], frames);
    }

    /// <summary>
    /// Many frames in a row reuse the buffer without corrupting data (buffer compaction).
    /// </summary>
    [Fact]
    public async Task ManyFrames_AreAllCorrect()
    {
        var expected = new List<byte[]>();
        using var ms = new MemoryStream();
        for (var i = 0; i < 300; i++)
        {
            var jpeg = FakeJpeg(1000 + i * 7, (byte)(i % 200 + 1));
            expected.Add(jpeg);
            ms.Write(Part(jpeg, i % 2 == 0));
        }

        var frames = await ReadAllAsync(new ChunkedStream(ms.ToArray(), 3000));

        Assert.Equal(expected.Count, frames.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], frames[i]);
        }
    }

    /// <summary>
    /// A cancelled token ends a pending read with an exception.
    /// </summary>
    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var parser = new MjpegFrameParser(new PendingStream());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await parser.ReadFrameAsync(cts.Token));
    }

    private sealed class PendingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
