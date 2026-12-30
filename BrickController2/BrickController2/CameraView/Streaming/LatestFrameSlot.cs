// Single-slot hand-over of the newest frame between the network reader and the decoder.
// There is deliberately no queue: an unconsumed frame is overwritten by the next one, so latency cannot build up.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.CameraView.Streaming;

/// <summary>
/// One JPEG frame together with its timing data, owned by a <see cref="LatestFrameSlot"/>.
/// </summary>
public sealed class SlotFrame
{
    /// <summary>
    /// Buffer holding the JPEG bytes; only the first <see cref="Length"/> bytes are valid.
    /// </summary>
    public byte[] Buffer { get; internal set; } = [];

    /// <summary>
    /// Number of valid bytes in <see cref="Buffer"/>.
    /// </summary>
    public int Length { get; internal set; }

    /// <summary>
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp taken when the frame was completely received.
    /// </summary>
    public long ArrivalTimestamp { get; internal set; }

    /// <summary>
    /// Running number of the frame within the slot, starting at 1.
    /// </summary>
    public long Sequence { get; internal set; }

    /// <summary>
    /// Number of the connection the frame came from (see <see cref="StreamHealth.Generation"/>).
    /// </summary>
    public long Generation { get; internal set; }

    /// <summary>
    /// The valid part of the buffer.
    /// </summary>
    public ReadOnlyMemory<byte> Data => new(Buffer, 0, Length);
}

/// <summary>
/// Triple buffer with one writer and one reader: the writer fills a private buffer and swaps it into the
/// "ready" position, the reader swaps the ready buffer into its private position. Neither side ever waits for
/// the other while copying; frames the reader did not take in time are counted as dropped.
/// </summary>
public sealed class LatestFrameSlot
{
    private readonly object _lock = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private SlotFrame _write = new();
    private SlotFrame _ready = new();
    private SlotFrame _read = new();
    private bool _hasReady;
    private long _sequence;
    private long _published;
    private long _dropped;

    /// <summary>
    /// Number of frames published so far.
    /// </summary>
    public long Published => Interlocked.Read(ref _published);

    /// <summary>
    /// Number of published frames that were overwritten before the reader took them.
    /// </summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>
    /// Copies a frame into the slot (writer side, one thread only).
    /// </summary>
    /// <param name="jpeg">The frame bytes; copied, the caller may reuse its buffer at once.</param>
    /// <param name="arrivalTimestamp">Stopwatch timestamp of the arrival.</param>
    public void Publish(ReadOnlySpan<byte> jpeg, long arrivalTimestamp, long generation = 0)
    {
        // The write buffer belongs to the writer alone, so the copy needs no lock.
        if (_write.Buffer.Length < jpeg.Length)
        {
            _write.Buffer = new byte[Math.Max(jpeg.Length, _write.Buffer.Length * 2)];
        }

        jpeg.CopyTo(_write.Buffer);
        _write.Length = jpeg.Length;
        _write.ArrivalTimestamp = arrivalTimestamp;
        _write.Generation = generation;

        lock (_lock)
        {
            _write.Sequence = ++_sequence;
            (_write, _ready) = (_ready, _write);
            if (_hasReady)
            {
                Interlocked.Increment(ref _dropped);
            }

            _hasReady = true;
        }

        Interlocked.Increment(ref _published);

        // Wake the reader; the semaphore is capped at one so repeated publishes do not pile up.
        // The count check avoids the (expensive) exception in the common case; the catch covers the race with a parallel publish.
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // A wake-up is pending already, which is fine.
            }
        }
    }

    /// <summary>
    /// Takes the newest frame if there is one (reader side, one thread only).
    /// The returned frame stays valid until the next call of this method.
    /// </summary>
    public bool TryTake(out SlotFrame frame)
    {
        lock (_lock)
        {
            if (!_hasReady)
            {
                frame = _read;
                return false;
            }

            (_read, _ready) = (_ready, _read);
            _hasReady = false;
            frame = _read;
            return true;
        }
    }

    /// <summary>
    /// Waits until a frame was published since the last wake-up.
    /// </summary>
    public Task WaitAsync(CancellationToken cancellationToken) => _signal.WaitAsync(cancellationToken);
}
