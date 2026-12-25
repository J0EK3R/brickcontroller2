// VersionInfo: splits the assembly informational version into the display version and the git revision.
namespace BrickController2.Host;

/// <summary>
/// The application version as shown in the web UI, the logs and on the command line.
/// </summary>
/// <param name="Display">Version text, for example "2026.3 (51)".</param>
/// <param name="Revision">Short git commit the host was built from, empty when unknown.</param>
public sealed record VersionInfo(string Display, string Revision)
{
    /// <summary>
    /// Parses an informational version of the form "display[+revision]".
    /// </summary>
    /// <param name="informationalVersion">Value of AssemblyInformationalVersion, may be null.</param>
    /// <returns>The parsed version; "0.0.0" without revision when the input is empty.</returns>
    public static VersionInfo Parse(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return new VersionInfo("0.0.0", string.Empty);
        }

        // The SDK appends "+<SourceRevisionId>" (possibly with further build metadata after another '+').
        var parts = informationalVersion.Split('+', 2);
        var revision = parts.Length > 1 ? parts[1].Split('+')[0].Trim() : string.Empty;
        return new VersionInfo(parts[0].Trim(), revision);
    }
}
