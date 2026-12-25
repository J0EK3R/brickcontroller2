// OpenPageRegistry: book-keeping of the creations and sequences that browser pages currently edit or play.
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.Linux.Platform;

/// <summary>
/// What a browser page does with the item it shows.
/// </summary>
public enum OpenPageKind
{
    /// <summary>
    /// The page edits a creation (creation page, controller profile page).
    /// </summary>
    CreationEditor,

    /// <summary>
    /// The page plays a creation (player page).
    /// </summary>
    Player,

    /// <summary>
    /// The page edits a sequence (sequence editor page).
    /// </summary>
    SequenceEditor,
}

/// <summary>
/// Snapshot of the open items, grouped like the MCP usage probe needs them.
/// </summary>
/// <param name="EditedCreationIds">Creations that a page edits.</param>
/// <param name="PlayedCreationIds">Creations that a player page shows.</param>
/// <param name="EditedSequenceIds">Sequences that a page edits.</param>
public sealed record OpenPageSnapshot(IReadOnlySet<int> EditedCreationIds, IReadOnlySet<int> PlayedCreationIds, IReadOnlySet<int> EditedSequenceIds);

/// <summary>
/// Singleton that knows which items the pages of all browser sessions have open. The web UI has no page stack that
/// could be walked (the MAUI probe does that), so every page registers itself here and the MCP usage probe of the host
/// reads the snapshot. A page that is gone is removed by its handle; a circuit that is closed drops all of its handles,
/// so a crashed browser cannot block changes for ever.
/// </summary>
public sealed class OpenPageRegistry
{
    private readonly object _lock = new();
    private readonly List<OpenPageHandle> _handles = new();

    /// <summary>
    /// Creates a handle for one page. The handle holds nothing until <see cref="OpenPageHandle.Set"/> is called.
    /// </summary>
    /// <param name="circuitId">Browser circuit that owns the page.</param>
    /// <param name="kind">What the page does with its item.</param>
    public OpenPageHandle Track(string circuitId, OpenPageKind kind)
    {
        var handle = new OpenPageHandle(this, circuitId, kind);
        lock (_lock)
        {
            _handles.Add(handle);
        }

        return handle;
    }

    /// <summary>
    /// Drops every handle of a closed circuit.
    /// </summary>
    /// <param name="circuitId">Browser circuit that is gone.</param>
    public void RemoveCircuit(string circuitId)
    {
        lock (_lock)
        {
            _handles.RemoveAll(h => h.CircuitId == circuitId);
        }
    }

    /// <summary>
    /// The items that are open right now in all circuits.
    /// </summary>
    public OpenPageSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new OpenPageSnapshot(
                Ids(OpenPageKind.CreationEditor),
                Ids(OpenPageKind.Player),
                Ids(OpenPageKind.SequenceEditor));
        }
    }

    // Ids of one kind; the caller holds the lock.
    private HashSet<int> Ids(OpenPageKind kind)
        => _handles.Where(h => h.Kind == kind && h.Id is not null).Select(h => h.Id!.Value).ToHashSet();

    // Removes a disposed handle.
    internal void Remove(OpenPageHandle handle)
    {
        lock (_lock)
        {
            _handles.Remove(handle);
        }
    }

    // Changes the id of a handle under the lock, so Snapshot never sees a half written value.
    internal void Update(OpenPageHandle handle, int? id)
    {
        lock (_lock)
        {
            handle.Id = id;
        }
    }
}

/// <summary>
/// The registration of one page. Dispose it when the page goes away.
/// </summary>
public sealed class OpenPageHandle : System.IDisposable
{
    private readonly OpenPageRegistry _registry;

    internal OpenPageHandle(OpenPageRegistry registry, string circuitId, OpenPageKind kind)
    {
        _registry = registry;
        CircuitId = circuitId;
        Kind = kind;
    }

    /// <summary>
    /// Browser circuit that owns the page.
    /// </summary>
    public string CircuitId { get; }

    /// <summary>
    /// What the page does with its item.
    /// </summary>
    public OpenPageKind Kind { get; }

    /// <summary>
    /// The item the page shows; null while it shows none (read by the registry under its lock).
    /// </summary>
    public int? Id { get; internal set; }

    /// <summary>
    /// Sets the item the page shows; null or an unknown id (0) means none.
    /// </summary>
    /// <param name="id">Creation or sequence id.</param>
    public void Set(int? id) => _registry.Update(this, id is > 0 ? id : null);

    /// <summary>
    /// Removes the page from the registry.
    /// </summary>
    public void Dispose() => _registry.Remove(this);
}
