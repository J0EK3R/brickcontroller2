using System.Collections;
using System.Collections.Generic;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// List that can be appended from thread-pool continuations while the test thread reads it. Every read works on a
/// snapshot, so enumerating never sees a half-written element and never throws because the list grew.
/// </summary>
/// <typeparam name="T">element type</typeparam>
internal sealed class SynchronizedList<T> : IReadOnlyList<T>
{
    private readonly object _lock = new();
    private readonly List<T> _items = new();

    /// <summary>Appends an element.</summary>
    public void Add(T item)
    {
        lock (_lock)
        {
            _items.Add(item);
        }
    }

    /// <inheritdoc />
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _items.Count;
            }
        }
    }

    /// <inheritdoc />
    public T this[int index]
    {
        get
        {
            lock (_lock)
            {
                return _items[index];
            }
        }
    }

    /// <summary>Copy of the current content.</summary>
    public T[] ToArray()
    {
        lock (_lock)
        {
            return _items.ToArray();
        }
    }

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)ToArray()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
