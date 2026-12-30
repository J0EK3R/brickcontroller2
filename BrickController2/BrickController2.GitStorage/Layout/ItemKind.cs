// The two kinds of items git storage keeps in a repository.
using System;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;

namespace BrickController2.GitStorage.Layout;

/// <summary>
/// Kind of a stored item. The value doubles as the type tag of the sharing payload (<c>bc2c</c> / <c>bc2s</c>).
/// </summary>
public enum ItemKind
{
    /// <summary>
    /// A creation (<c>bc2c</c>).
    /// </summary>
    Creation,

    /// <summary>
    /// A sequence (<c>bc2s</c>).
    /// </summary>
    Sequence,
}

/// <summary>
/// Helpers that map an <see cref="ItemKind"/> to its type tag and back.
/// </summary>
public static class ItemKinds
{
    /// <summary>
    /// The sharing type tag of a kind (<c>bc2c</c> or <c>bc2s</c>).
    /// </summary>
    /// <param name="kind">The kind.</param>
    public static string Tag(this ItemKind kind) => kind switch
    {
        ItemKind.Creation => Creation.Type,
        ItemKind.Sequence => Sequence.Type,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// The kind of a shareable item.
    /// </summary>
    /// <param name="item">A creation or a sequence.</param>
    public static ItemKind KindOf(IShareable item) => item switch
    {
        Creation => ItemKind.Creation,
        Sequence => ItemKind.Sequence,
        _ => throw new ArgumentException("Only creations and sequences can be stored.", nameof(item)),
    };

    /// <summary>
    /// The local database id of a creation or sequence (not stable across devices, only used for local links).
    /// </summary>
    /// <param name="item">A creation or a sequence.</param>
    public static int LocalId(IShareable item) => item switch
    {
        Creation creation => creation.Id,
        Sequence sequence => sequence.Id,
        _ => throw new ArgumentException("Only creations and sequences can be stored.", nameof(item)),
    };

    /// <summary>
    /// The key under which the sync state of a local item is stored (<c>bc2c:12</c>).
    /// </summary>
    /// <param name="item">A creation or a sequence.</param>
    public static string LinkKey(IShareable item) => $"{KindOf(item).Tag()}:{LocalId(item)}";
}
