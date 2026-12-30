// Where the module keeps its non-secret data.

namespace BrickController2.GitStorage.Settings;

/// <summary>
/// Platform seam of the module: the folder for the sync state file.
/// </summary>
public interface IGitStorageEnvironment
{
    /// <summary>
    /// Writable folder of the app.
    /// </summary>
    string DataDirectory { get; }
}

/// <summary>
/// MAUI implementation: the app data directory.
/// </summary>
public sealed class MauiGitStorageEnvironment : IGitStorageEnvironment
{
    /// <inheritdoc />
    public string DataDirectory => Microsoft.Maui.Storage.FileSystem.AppDataDirectory;
}
