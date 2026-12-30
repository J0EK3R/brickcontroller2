// Pulls JPEG frames out of an MJPEG byte stream (multipart/x-mixed-replace or a bare concatenation of JPEGs).
// Pure code without network or UI types, so it can be unit tested with plain streams.
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// Reads JPEG frames from a stream. The parser is tolerant on purpose: it does not depend on the multipart boundary,
/// it looks for the JPEG start marker (FF D8) and ends the frame either at the length given by a
/// <c>Content-Length</c> part header or, without that header, at the JPEG end marker (FF D9).
/// Everything between two frames (boundary lines, other headers, garbage) is skipped.
/// A single pooled buffer is reused for all frames, the returned frame is only valid until the next read.
/// </summary>
public sealed class MjpegFrameParser : IDisposable
{
    /// <summary>
    /// Default upper limit of one frame; a larger frame aborts the parse (the caller reconnects).
    /// </summary>
    public const int DefaultMaxFrameBytes = 4 * 1024 * 1024;

    // Space for the part headers in front of a frame and for read-ahead data.
    private const int HeaderAllowance = 64 * 1024;

    // Only this many bytes in front of the start marker are searched for part headers.
    private const int HeaderSearchBytes = 1024;

    // Name of the optional part header with the capture time of the frame (milliseconds since the Unix epoch).

    private static ReadOnlySpan<byte> LengthHeader => "content-length:"u8;

    private readonly Stream _stream;
    private readonly int _maxFrameBytes;
    private readonly int _readSize;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private bool _disposed;

    /// <summary>
    /// Creates a parser for the given stream.
    /// </summary>
    /// <param name="stream">Source of the MJPEG data.</param>
    /// <param name="maxFrameBytes">Largest accepted frame.</param>
    /// <param name="readSize">Size of one read call on the stream.</param>
    public MjpegFrameParser(Stream stream, int maxFrameBytes = DefaultMaxFrameBytes, int readSize = 64 * 1024)
    {
        _stream = stream;
        _maxFrameBytes = maxFrameBytes;
        _readSize = readSize;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(readSize * 2, 128 * 1024));
    }

    /// <summary>
    /// The last frame returned by <see cref="ReadFrameAsync"/>; valid until the next call.
    /// </summary>
    public ReadOnlyMemory<byte> Frame { get; private set; }

    /// <summary>
    /// Reads the next frame.
    /// </summary>
    /// <returns>True when a frame is available in <see cref="Frame"/>, false when the stream ended (a truncated last frame is dropped).</returns>
    /// <exception cref="InvalidDataException">The frame is larger than the configured limit.</exception>
    public async ValueTask<bool> ReadFrameAsync(CancellationToken cancellationToken)
    {
        Frame = default;

        // Offsets below are relative to _start because Fill may move the data to the front of the buffer.
        var soi = await FindStartMarkerAsync(cancellationToken).ConfigureAwait(false);
        if (soi < 0)
        {
            return false;
        }

        ParseHeaders(soi, out var contentLength);
        var frameLength = contentLength > 0
            ? await WaitForLengthAsync(soi, contentLength, cancellationToken).ConfigureAwait(false)
            : await FindEndMarkerAsync(soi, cancellationToken).ConfigureAwait(false);
        if (frameLength < 0)
        {
            return false;
        }

        Frame = new ReadOnlyMemory<byte>(_buffer, _start + soi, frameLength);
        _start += soi + frameLength;
        return true;
    }

    /// <summary>
    /// Returns the pooled buffer.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
    }

    /// <summary>
    /// Waits until the JPEG start marker is in the buffer; returns its offset relative to the unread data, -1 at stream end.
    /// </summary>
    private async ValueTask<int> FindStartMarkerAsync(CancellationToken cancellationToken)
    {
        var scanned = 0;
        while (true)
        {
            var index = IndexOfMarker(0xD8, scanned);
            if (index >= 0)
            {
                return index;
            }

            // The last byte may be the first half of a marker, so do not skip it next time.
            scanned = Math.Max(0, _end - _start - 1);
            if (scanned > HeaderAllowance)
            {
                // No frame start for a long time: drop the garbage, keep the last byte.
                _start = _end - 1;
                scanned = 0;
            }

            if (!await FillAsync(cancellationToken).ConfigureAwait(false))
            {
                return -1;
            }
        }
    }

    /// <summary>
    /// Waits for <paramref name="length"/> bytes starting at the start marker; returns the frame length or -1 at stream end.
    /// </summary>
    private async ValueTask<int> WaitForLengthAsync(int soi, long length, CancellationToken cancellationToken)
    {
        if (length > _maxFrameBytes)
        {
            throw new InvalidDataException($"Frame of {length} bytes exceeds the limit of {_maxFrameBytes} bytes.");
        }

        while (_end - _start - soi < length)
        {
            if (!await FillAsync(cancellationToken).ConfigureAwait(false))
            {
                return -1;
            }
        }

        return (int)length;
    }

    /// <summary>
    /// Waits for the JPEG end marker after the start marker; returns the frame length or -1 at stream end.
    /// </summary>
    private async ValueTask<int> FindEndMarkerAsync(int soi, CancellationToken cancellationToken)
    {
        var scanned = soi + 2;
        while (true)
        {
            var index = IndexOfMarker(0xD9, scanned);
            if (index >= 0)
            {
                return index + 2 - soi;
            }

            scanned = Math.Max(soi + 2, _end - _start - 1);
            if (scanned - soi > _maxFrameBytes)
            {
                throw new InvalidDataException($"No end of frame within {_maxFrameBytes} bytes.");
            }

            if (!await FillAsync(cancellationToken).ConfigureAwait(false))
            {
                return -1;
            }
        }
    }

    /// <summary>
    /// Finds the marker FF xx in the unread data from the given relative offset on; returns the relative offset of the FF or -1.
    /// </summary>
    private int IndexOfMarker(byte second, int from)
    {
        var data = new ReadOnlySpan<byte>(_buffer, _start, _end - _start);
        for (var i = from; i + 1 < data.Length; i++)
        {
            // Jump to the next FF with the vectorised search, then check its successor.
            var ff = data[i..].IndexOf((byte)0xFF);
            if (ff < 0 || i + ff + 1 >= data.Length)
            {
                return -1;
            }

            i += ff;
            if (data[i + 1] == second)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Looks into the bytes in front of the start marker for the part headers of this frame.
    /// </summary>
    private void ParseHeaders(int soi, out long contentLength)
    {
        var from = Math.Max(0, soi - HeaderSearchBytes);
        var region = new ReadOnlySpan<byte>(_buffer, _start + from, soi - from);
        contentLength = TryReadNumber(region, LengthHeader, out var length) ? length : 0;
    }

    /// <summary>
    /// Finds a header line (case-insensitive name, lower case given) and reads its decimal value.
    /// </summary>
    private static bool TryReadNumber(ReadOnlySpan<byte> region, ReadOnlySpan<byte> lowerName, out long value)
    {
        value = 0;
        // Search from the end: the headers of this frame are the last ones in front of the start marker.
        for (var i = region.Length - lowerName.Length; i >= 0; i--)
        {
            if (!StartsWithIgnoreCase(region[i..], lowerName) || (i > 0 && region[i - 1] != (byte)'\n'))
            {
                continue;
            }

            var pos = i + lowerName.Length;
            while (pos < region.Length && region[pos] == (byte)' ')
            {
                pos++;
            }

            var digits = 0;
            long number = 0;
            while (pos < region.Length && region[pos] is >= (byte)'0' and <= (byte)'9' && digits < 18)
            {
                number = number * 10 + (region[pos] - (byte)'0');
                pos++;
                digits++;
            }

            value = number;
            return digits > 0;
        }

        return false;
    }

    private static bool StartsWithIgnoreCase(ReadOnlySpan<byte> text, ReadOnlySpan<byte> lowerPrefix)
    {
        for (var i = 0; i < lowerPrefix.Length; i++)
        {
            var c = text[i];
            if (c is >= (byte)'A' and <= (byte)'Z')
            {
                c += 32;
            }

            if (c != lowerPrefix[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads more data into the buffer (compacting or growing it first); false at stream end.
    /// </summary>
    private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        // Move the unread data to the front so the tail is free again.
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }

        if (_buffer.Length - _end < _readSize)
        {
            GrowBuffer();
        }

        var read = await _stream.ReadAsync(_buffer.AsMemory(_end, _readSize), cancellationToken).ConfigureAwait(false);
        _end += read;
        return read > 0;
    }

    /// <summary>
    /// Doubles the buffer up to the limit (largest frame plus header allowance).
    /// </summary>
    private void GrowBuffer()
    {
        var limit = _maxFrameBytes + HeaderAllowance + _readSize;
        if (_buffer.Length >= limit)
        {
            throw new InvalidDataException($"Frame exceeds the limit of {_maxFrameBytes} bytes.");
        }

        var bigger = ArrayPool<byte>.Shared.Rent(Math.Min(limit, _buffer.Length * 2));
        Buffer.BlockCopy(_buffer, 0, bigger, 0, _end);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = bigger;
    }
}
