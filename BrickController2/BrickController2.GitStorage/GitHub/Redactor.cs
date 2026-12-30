// Removes secrets from every text that may reach a log line, a dialog or a commit message.
using System.Text.RegularExpressions;

namespace BrickController2.GitStorage.GitHub;

/// <summary>
/// Replaces access tokens by <c>***</c>. Applied to every exception message, dialog text and commit message,
/// so a token can never leak through an error path.
/// </summary>
public static partial class Redactor
{
    // GitHub token families: fine-grained (github_pat_), classic (ghp_), OAuth (gho_), user-to-server (ghu_),
    // server-to-server (ghs_) and refresh (ghr_) tokens
    [GeneratedRegex(@"(github_pat_|gh[pousr]_)[A-Za-z0-9_]{8,}")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"(?i)(bearer|token)\s+[A-Za-z0-9_\-\.]{8,}")]
    private static partial Regex HeaderPattern();

    /// <summary>
    /// Removes known token shapes and the given exact secrets from a text.
    /// </summary>
    /// <param name="text">Text that may contain secrets.</param>
    /// <param name="secrets">Exact secret values to remove as well (device codes, the current token).</param>
    /// <returns>The text with every secret replaced by <c>***</c>.</returns>
    public static string Redact(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = text;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
            {
                result = result.Replace(secret, "***");
            }
        }

        result = TokenPattern().Replace(result, "***");
        return HeaderPattern().Replace(result, "$1 ***");
    }
}
