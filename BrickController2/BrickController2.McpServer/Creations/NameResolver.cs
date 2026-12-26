// Name rules and unique name search shared by all creation and sequence tools.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.McpServer.Control;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// Name checks (trimmed, 1..100 characters, no control characters) and the search for a free name. Names are compared
/// case-insensitively, which is stricter than the app (it compares ordinally) and keeps the by-name lookup of the tools
/// unambiguous.
/// </summary>
public static class NameResolver
{
    /// <summary>
    /// Last suffix tried by <see cref="Unique"/>.
    /// </summary>
    public const int MaxSuffix = 999;

    /// <summary>
    /// Trims a name and checks the rules.
    /// </summary>
    /// <param name="raw">The name as given.</param>
    /// <param name="where">Where it came from (argument or JSON path), for the error text.</param>
    /// <returns>The trimmed name.</returns>
    public static string Clean(string? raw, string where)
    {
        var name = raw?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw ControlErrors.Make(ControlErrors.InvalidName, $"{where}: the name must not be empty.");
        }

        if (name.Length > BundleLimits.MaxNameChars)
        {
            throw ControlErrors.Make(ControlErrors.InvalidName, $"{where}: the name is longer than {BundleLimits.MaxNameChars} characters.");
        }

        return name.Any(char.IsControl)
            ? throw ControlErrors.Make(ControlErrors.InvalidName, $"{where}: the name must not contain control characters.")
            : name;
    }

    /// <summary>
    /// Whether two names are the same (case-insensitive).
    /// </summary>
    public static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The name itself when free, otherwise <c>"name 1"</c>, <c>"name 2"</c> ... up to 999.
    /// </summary>
    /// <param name="name">The wanted name.</param>
    /// <param name="taken">Whether a name is already used.</param>
    /// <param name="kind">What is named (for the error text).</param>
    public static string Unique(string name, Func<string, bool> taken, string kind)
    {
        if (!taken(name))
        {
            return name;
        }

        for (var suffix = 1; suffix <= MaxSuffix; suffix++)
        {
            var candidate = $"{name} {suffix}";
            if (!taken(candidate))
            {
                return candidate;
            }
        }

        throw ControlErrors.Make(ControlErrors.NameTaken, $"No free {kind} name found for '{name}' (tried up to {MaxSuffix}).");
    }

    /// <summary>
    /// The number of a copy name: <c>"Test 3"</c> is copy 3 of <c>"Test"</c> (the names <see cref="Unique"/> hands out).
    /// </summary>
    /// <param name="baseName">The name of the original.</param>
    /// <param name="candidate">The name of a stored item.</param>
    /// <returns>The copy number (1 to 999), or null when the candidate is not a copy name of the original.</returns>
    public static int? CopyNumber(string baseName, string candidate)
    {
        if (candidate.Length <= baseName.Length + 1
            || !candidate.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
            || candidate[baseName.Length] != ' ')
        {
            return null;
        }

        var digits = candidate[(baseName.Length + 1)..];

        // Plain digits only, no sign, no leading zero, no trailing text ("Test 1a", "Test 01" are not copies).
        return digits.All(char.IsAsciiDigit) && digits[0] != '0' && int.TryParse(digits, out var number) && number <= MaxSuffix
            ? number
            : null;
    }

    /// <summary>
    /// Whether a name is used by any item of the list (case-insensitive).
    /// </summary>
    /// <param name="names">The used names.</param>
    /// <param name="name">The name to look for.</param>
    public static bool Contains(IEnumerable<string> names, string name) => names.Any(n => Same(n, name));
}
