// Snapshots: tolerant copies of collections that other threads (scan, connect) may change while the UI reads them.
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.Web.Services;

/// <summary>
/// Helper for reading core collections (ObservableCollection) from UI threads.
/// </summary>
public static class Snapshots
{
    /// <summary>
    /// Copies a sequence; retries when the collection changes during the copy.
    /// </summary>
    /// <typeparam name="T">Element type.</typeparam>
    /// <param name="source">Collection to copy.</param>
    public static IReadOnlyList<T> Take<T>(IEnumerable<T> source)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return source.ToArray();
            }
            catch (InvalidOperationException)
            {
                // the collection was modified while enumerating: try again
            }
        }

        return [];
    }
}
