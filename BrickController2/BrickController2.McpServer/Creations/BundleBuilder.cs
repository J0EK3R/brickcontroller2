// Builds the export bundle of stored creations and sequences.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.CreationManagement;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// A built bundle plus the sequence names that creations reference but the store does not have.
/// </summary>
/// <param name="Bundle">The bundle.</param>
/// <param name="MissingSequences">Referenced sequences that do not exist (dangling names stay in the actions).</param>
public sealed record BuiltBundle(Bundle Bundle, IReadOnlyList<string> MissingSequences);

/// <summary>
/// Turns stored items into a bundle. Everything goes through the DTOs, so the live objects are never serialised.
/// </summary>
public static class BundleBuilder
{
    /// <summary>
    /// Builds a bundle of creations; the sequences they play are included when asked.
    /// </summary>
    /// <param name="creations">The creations.</param>
    /// <param name="sequences">All stored sequences.</param>
    /// <param name="includeSequences">Whether the referenced sequences go into the bundle.</param>
    public static BuiltBundle ForCreations(IEnumerable<Creation> creations, IEnumerable<Sequence> sequences, bool includeSequences)
    {
        var bundle = new Bundle();
        var referenced = new List<string>();
        foreach (var creation in creations)
        {
            bundle.Creations.Add(ModelMapper.FromModel(creation));
            referenced.AddRange(creation.ControllerProfiles.SelectMany(p => p.ControllerEvents).SelectMany(e => e.ControllerActions)
                .Where(CreationQueries.UsesSequence).Select(a => a.SequenceName));
        }

        var stored = sequences.ToList();
        var missing = new List<string>();
        foreach (var name in referenced.Distinct(StringComparer.Ordinal))
        {
            var sequence = stored.FirstOrDefault(s => s.Name == name);
            if (sequence is null)
            {
                missing.Add(name);
            }
            else if (includeSequences)
            {
                bundle.Sequences.Add(ModelMapper.FromModel(sequence));
            }
        }

        return new BuiltBundle(bundle, missing);
    }

    /// <summary>
    /// Builds a bundle of sequences only.
    /// </summary>
    /// <param name="sequences">The sequences.</param>
    public static Bundle ForSequences(IEnumerable<Sequence> sequences)
    {
        var bundle = new Bundle();
        bundle.Sequences.AddRange(sequences.Select(ModelMapper.FromModel));
        return bundle;
    }
}
