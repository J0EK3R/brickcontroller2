// Layout rules of the repository: everything BC2 owns lives below "bc2/"; nothing else may be touched.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace BrickController2.GitStorage.Layout;

/// <summary>
/// Pure functions about repository paths: the prefix guard, item paths, slugs and collision handling.
/// The repository may be shared with other apps, so every write path is checked against <see cref="Prefix"/>.
/// </summary>
public static class RepoLayout
{
    /// <summary>
    /// Top-level folder owned by BrickController2. Every path that is written or deleted must start with it.
    /// </summary>
    public const string Prefix = "bc2/";

    /// <summary>
    /// Marker file with the format version, created together with the first upload.
    /// </summary>
    public const string MarkerPath = "bc2/bc2.json";

    /// <summary>
    /// Content of the marker file (format 1).
    /// </summary>
    public const string MarkerContent = "{\n  \"format\": 1,\n  \"app\": \"brickcontroller2\"\n}\n";

    /// <summary>
    /// Highest marker format this app version understands.
    /// </summary>
    public const int SupportedFormat = 1;

    /// <summary>
    /// Items bigger than this are not read from the repository (a creation is a few kilobytes).
    /// </summary>
    public const long MaxItemBytes = 1_000_000;

    /// <summary>
    /// Longest slug (file name part) in characters.
    /// </summary>
    public const int MaxSlugLength = 60;

    private const string CreationsFolder = "bc2/creations/";
    private const string SequencesFolder = "bc2/sequences/";
    private const string CreationSuffix = ".bc2c.json";
    private const string SequenceSuffix = ".bc2s.json";
    private const string QrSuffix = ".qr.png";

    /// <summary>
    /// The path of an item file.
    /// </summary>
    /// <param name="kind">Kind of the item.</param>
    /// <param name="slug">File name part chosen by <see cref="MakeSlug"/>.</param>
    public static string PathFor(ItemKind kind, string slug)
        => kind == ItemKind.Creation ? CreationsFolder + slug + CreationSuffix : SequencesFolder + slug + SequenceSuffix;

    /// <summary>
    /// Recognizes an item path: exactly <c>bc2/creations/&lt;one segment&gt;.bc2c.json</c> or the sequence counterpart.
    /// Everything else below <c>bc2/</c> is not an item and is ignored.
    /// </summary>
    /// <param name="path">Full path in the repository.</param>
    /// <param name="kind">Kind of the item.</param>
    /// <param name="slug">The file name part.</param>
    /// <returns>True for an item path.</returns>
    public static bool TryParseItemPath(string path, out ItemKind kind, out string slug)
    {
        kind = default;
        slug = string.Empty;
        string folder, suffix;
        if (path.StartsWith(CreationsFolder, StringComparison.Ordinal) && path.EndsWith(CreationSuffix, StringComparison.Ordinal))
        {
            (kind, folder, suffix) = (ItemKind.Creation, CreationsFolder, CreationSuffix);
        }
        else if (path.StartsWith(SequencesFolder, StringComparison.Ordinal) && path.EndsWith(SequenceSuffix, StringComparison.Ordinal))
        {
            (kind, folder, suffix) = (ItemKind.Sequence, SequencesFolder, SequenceSuffix);
        }
        else
        {
            return false;
        }

        var middle = path.Substring(folder.Length, path.Length - folder.Length - suffix.Length);
        if (middle.Length == 0 || middle.Contains('/'))
        {
            return false;
        }

        slug = middle;
        return true;
    }

    /// <summary>
    /// The path of the QR image that belongs to an item file: same folder and slug, suffix <c>.qr.png</c>.
    /// The image is derived data and never an item of its own (<see cref="TryParseItemPath"/> does not recognize it).
    /// </summary>
    /// <param name="itemPath">Path of the item JSON.</param>
    /// <returns>The image path, or null when <paramref name="itemPath"/> is not an item path.</returns>
    public static string? QrPathFor(string itemPath)
    {
        if (!TryParseItemPath(itemPath, out var kind, out var slug))
        {
            return null;
        }

        return (kind == ItemKind.Creation ? CreationsFolder : SequencesFolder) + slug + QrSuffix;
    }

    /// <summary>
    /// Refuses every path BC2 must not write or delete: outside <see cref="Prefix"/>, traversal, odd separators.
    /// This is the single guard in front of every commit.
    /// </summary>
    /// <param name="path">Path in the repository.</param>
    /// <exception cref="InvalidOperationException">The path is not allowed.</exception>
    public static void GuardWritePath(string path)
    {
        var ok = path.StartsWith(Prefix, StringComparison.Ordinal)
                 && path.Length > Prefix.Length
                 && path.Length < 250
                 && !path.EndsWith('/')
                 && !path.Contains('\\')
                 && !path.Contains("//", StringComparison.Ordinal)
                 && path.Split('/').All(segment => segment.Length > 0 && segment != "." && segment != ".." && segment.All(c => !char.IsControl(c)));
        if (!ok)
        {
            throw new InvalidOperationException("Refusing to touch a path outside bc2/: " + path);
        }
    }

    /// <summary>
    /// Makes an item name safe as a file name: keeps letters, digits, space, '-', '_' and inner dots, replaces everything
    /// else by '_', shortens to <see cref="MaxSlugLength"/> and never returns an empty text.
    /// </summary>
    /// <param name="name">The item name.</param>
    public static string MakeSlug(string name)
    {
        var builder = new StringBuilder();
        foreach (var rune in (name ?? string.Empty).Trim().EnumerateRunes())
        {
            if (builder.Length >= MaxSlugLength)
            {
                break;
            }

            var keep = Rune.IsLetterOrDigit(rune) || rune.Value is '-' or '_' or ' ' or '.';
            builder.Append(keep ? rune.ToString() : "_");
        }

        // leading dots would make hidden files, trailing dots and spaces are not valid on Windows checkouts
        var text = builder.ToString();
        var start = 0;
        while (start < text.Length && text[start] == '.')
        {
            start++;
        }

        var end = text.Length;
        while (end > start && text[end - 1] is '.' or ' ')
        {
            end--;
        }

        var cleaned = new string('_', start) + text.Substring(start, end - start) + new string('_', text.Length - end);
        return cleaned.Length == 0 ? "item" : cleaned;
    }

    /// <summary>
    /// Chooses the path for an item that is not linked yet. The slug of the name is used unless another item
    /// already owns the path, or the repository has a path that differs only in letter case (a case-insensitive
    /// checkout would merge them); then <c>-2</c>, <c>-3</c>, ... is appended. A repository file with exactly the
    /// same path is NOT avoided: it is reported as a conflict to the user.
    /// </summary>
    /// <param name="kind">Kind of the item.</param>
    /// <param name="name">Name of the item.</param>
    /// <param name="pathsOfOtherItems">Paths linked to other local items.</param>
    /// <param name="repositoryPaths">Paths currently in the repository.</param>
    public static string ChoosePath(ItemKind kind, string name, IEnumerable<string> pathsOfOtherItems, IEnumerable<string> repositoryPaths)
    {
        var taken = new HashSet<string>(pathsOfOtherItems, StringComparer.OrdinalIgnoreCase);
        var remote = repositoryPaths.ToList();
        var slug = MakeSlug(name);
        for (var counter = 1; ; counter++)
        {
            var candidate = PathFor(kind, counter == 1 ? slug : $"{slug}-{counter}");
            var caseClash = remote.Any(p => string.Equals(p, candidate, StringComparison.OrdinalIgnoreCase) && !string.Equals(p, candidate, StringComparison.Ordinal));
            if (!taken.Contains(candidate) && !caseClash)
            {
                return candidate;
            }
        }
    }
}
