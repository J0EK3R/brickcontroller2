// Thread-safe, bounded, cursor based ring buffer used for the trace and the BLE traffic capture.
using System;
using System.Collections.Generic;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// One buffered item together with its sequence number.
/// </summary>
/// <typeparam name="T">Type of the buffered item.</typeparam>
/// <param name="Seq">Monotonically increasing sequence number (the first item has number 1).</param>
/// <param name="Item">The buffered item.</param>
public readonly record struct RingEntry<T>(long Seq, T Item);

/// <summary>
/// Result of <see cref="RingBuffer{T}.ReadSince"/>.
/// </summary>
/// <typeparam name="T">Type of the buffered item.</typeparam>
/// <param name="Entries">The matching entries, oldest first.</param>
/// <param name="NextCursor">Value to pass as <c>since</c> in the next call to receive only newer entries.</param>
/// <param name="OldestSeq">Sequence number of the oldest entry still in the buffer (equals <c>NextSeq</c> when empty).</param>
/// <param name="Dropped">Number of entries lost between the requested cursor and the oldest available entry.</param>
public sealed record RingReadResult<T>(IReadOnlyList<RingEntry<T>> Entries, long NextCursor, long OldestSeq, long Dropped);

/// <summary>
/// Fixed capacity buffer that keeps the newest entries. Appending is O(1) and never blocks for long
/// (one short lock); readers pull entries with a cursor, so a polling client never sees an entry twice.
/// </summary>
/// <typeparam name="T">Type of the buffered item.</typeparam>
public sealed class RingBuffer<T>
{
    private readonly object _lock = new();
    private RingEntry<T>[] _items;
    private int _start;   // index of the oldest entry
    private int _count;   // number of valid entries
    private long _nextSeq = 1;

    /// <summary>
    /// Creates the buffer.
    /// </summary>
    /// <param name="capacity">Maximum number of entries kept (at least 1).</param>
    public RingBuffer(int capacity)
    {
        _items = new RingEntry<T>[Math.Max(1, capacity)];
    }

    /// <summary>
    /// Maximum number of entries kept.
    /// </summary>
    public int Capacity
    {
        get { lock (_lock) { return _items.Length; } }
    }

    /// <summary>
    /// Number of entries currently kept.
    /// </summary>
    public int Count
    {
        get { lock (_lock) { return _count; } }
    }

    /// <summary>
    /// Sequence number the next appended entry will get.
    /// </summary>
    public long NextSeq
    {
        get { lock (_lock) { return _nextSeq; } }
    }

    /// <summary>
    /// Sequence number of the oldest entry in the buffer (equals <see cref="NextSeq"/> when empty).
    /// </summary>
    public long OldestSeq
    {
        get { lock (_lock) { return OldestSeqUnlocked(); } }
    }

    /// <summary>
    /// Appends an entry; the oldest entry is overwritten when the buffer is full.
    /// </summary>
    /// <param name="item">The item to append.</param>
    /// <returns>The sequence number assigned to the item.</returns>
    public long Append(T item)
    {
        lock (_lock)
        {
            var seq = _nextSeq++;
            var index = (_start + _count) % _items.Length;
            if (_count == _items.Length)
            {
                // Full: overwrite the oldest slot and advance the start.
                index = _start;
                _start = (_start + 1) % _items.Length;
            }
            else
            {
                _count++;
            }

            _items[index] = new RingEntry<T>(seq, item);
            return seq;
        }
    }

    /// <summary>
    /// Removes all entries; the sequence numbers keep increasing so open cursors stay valid.
    /// </summary>
    /// <returns>The number of removed entries.</returns>
    public int Clear()
    {
        lock (_lock)
        {
            var removed = _count;
            Array.Clear(_items);
            _start = 0;
            _count = 0;
            return removed;
        }
    }

    /// <summary>
    /// Changes the capacity, keeping the newest entries that still fit.
    /// </summary>
    /// <param name="capacity">New capacity (at least 1).</param>
    public void Resize(int capacity)
    {
        capacity = Math.Max(1, capacity);
        lock (_lock)
        {
            if (capacity == _items.Length)
            {
                return;
            }

            var keep = Math.Min(_count, capacity);
            var newItems = new RingEntry<T>[capacity];
            for (var i = 0; i < keep; i++)
            {
                // Copy the newest 'keep' entries in order.
                newItems[i] = _items[(_start + _count - keep + i) % _items.Length];
            }

            _items = newItems;
            _start = 0;
            _count = keep;
        }
    }

    /// <summary>
    /// Reads entries with sequence number >= <paramref name="since"/>.
    /// </summary>
    /// <param name="since">First sequence number wanted; 0 means "from the oldest available entry".</param>
    /// <param name="max">Maximum number of entries to return.</param>
    /// <param name="filter">Optional predicate; entries that do not match are skipped (but the cursor moves past them).</param>
    /// <returns>The entries and the cursor for the next call.</returns>
    public RingReadResult<T> ReadSince(long since, int max, Func<T, bool>? filter = null)
    {
        lock (_lock)
        {
            var oldest = OldestSeqUnlocked();
            if (since > _nextSeq)
            {
                // A cursor from the future means the app was restarted (sequence numbers began again): start over.
                since = 0;
            }

            var dropped = since > 0 && since < oldest ? oldest - since : 0;
            var from = Math.Max(since, oldest);

            var result = new List<RingEntry<T>>();
            var next = _nextSeq;
            for (var seq = from; seq < _nextSeq; seq++)
            {
                if (result.Count >= max)
                {
                    // Stopped because of 'max': continue right after the last returned entry.
                    next = seq;
                    break;
                }

                var entry = _items[(_start + (int)(seq - oldest)) % _items.Length];
                if (filter is null || filter(entry.Item))
                {
                    result.Add(entry);
                }
            }

            return new RingReadResult<T>(result, next, oldest, dropped);
        }
    }

    // Must be called with the lock held.
    private long OldestSeqUnlocked() => _nextSeq - _count;
}
