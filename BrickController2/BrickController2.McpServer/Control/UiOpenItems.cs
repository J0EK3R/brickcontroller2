// What the UI currently has open: creations and sequences that are edited or played.
using System.Collections.Generic;

namespace BrickController2.McpServer.Control;

/// <summary>
/// The creations and sequences that pages of the app work on right now. Tools that change the store refuse these items,
/// because an open editor holds unsaved state that a change would overwrite.
/// </summary>
/// <param name="EditedCreationIds">Creations open on a creation page or on one of its profile pages.</param>
/// <param name="PlayedCreationIds">Creations open in the player.</param>
/// <param name="EditedSequenceIds">Sequences open in the sequence editor.</param>
public sealed record UiOpenItems(IReadOnlySet<int> EditedCreationIds, IReadOnlySet<int> PlayedCreationIds, IReadOnlySet<int> EditedSequenceIds)
{
    /// <summary>
    /// No page is open (the answer of a host without pages).
    /// </summary>
    public static UiOpenItems None { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>());
}
