// LinuxGitSeams: replacements for the MAUI bound seams of the git storage block.
using System;
using System.Threading.Tasks;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Settings;
using BrickController2.Linux.Extensions;
using BrickController2.Linux.Ext.Secrets;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.ViewModels;
using Newtonsoft.Json;

namespace BrickController2.Linux.Ext.GitStorage;

/// <summary>
/// <see cref="IGitStorageEnvironment"/> of the Linux host: the sync state file lives in the data folder of the host.
/// </summary>
/// <param name="dataDirectory">The data folder of the host.</param>
public sealed class LinuxGitStorageEnvironment(string dataDirectory) : IGitStorageEnvironment
{
    /// <inheritdoc />
    public string DataDirectory { get; } = dataDirectory;
}

/// <summary>
/// Keeps the git credentials (access token, or the tokens of the GitHub App) in the 0600 secrets file of the host, next to
/// the MCP token and the MQTT password. MAUI SecureStorage does not exist on this host, so the credentials are NOT encrypted:
/// <see cref="IsEncrypted"/> is false, which makes the settings row say "Stored without encryption on this device.".
/// </summary>
/// <param name="file">The shared secrets file (mode 0600).</param>
public sealed class GitFileSecretStore(SecretFile file) : IGitSecretStore
{
    private const string Key = "git.credentials";

    /// <inheritdoc />
    public bool IsEncrypted => false;

    /// <inheritdoc />
    public Task<GitCredentials?> LoadAsync()
    {
        var json = file.Read(Key);
        return Task.FromResult(json is null ? null : JsonConvert.DeserializeObject<GitCredentials>(json));
    }

    /// <inheritdoc />
    public Task SaveAsync(GitCredentials credentials)
    {
        file.Write(Key, JsonConvert.SerializeObject(credentials));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ClearAsync()
    {
        // an empty value removes the key
        file.Write(Key, string.Empty);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Clipboard of the sign-in dialog: the code goes to the clipboard of the browser (through the host's clipboard relay).
/// The server cannot open a page in the browser of the user; the dialog shows the GitHub address as a clickable link instead.
/// </summary>
/// <param name="copy">Copies text in the browser of the most recent session (<see cref="LinuxExtensionContext.CopyText"/>).</param>
public sealed class LinuxGitSignInPlatform(Func<string, Task> copy) : IGitSignInPlatform
{
    /// <inheritdoc />
    public async Task CopyAndOpenAsync(string userCode, string verificationUri)
    {
        try
        {
            await copy(userCode);
        }
        catch (Exception)
        {
            // no browser session or a refused copy: the code stays visible in the dialog
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The web dialogs are plain task completions guarded by their own locking, so any thread may close them: the action runs
    /// where it is called (there is no UI thread to hop to on this host).
    /// </remarks>
    public Task RunOnUiThreadAsync(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RunOnUiThreadAsync(Func<Task> action) => action();
}

/// <summary>
/// <see cref="INavigationService"/> of the web UI. It has no page stack; the only page the git storage module opens by
/// itself is the repository browser (a route of the web UI), which the navigation relay shows in the browser.
/// </summary>
/// <param name="relay">Moves the browser of the most recent session to a page.</param>
public sealed class LinuxNavigationService(NavigationRelay relay) : INavigationService
{
    /// <inheritdoc />
    public Task NavigateToAsync<T>(NavigationParameters? parameters = null) where T : PageViewModelBase
    {
        if (typeof(T) != typeof(RepositoryBrowserPageViewModel))
        {
            throw new NotSupportedException($"The web UI cannot open {typeof(T).Name}.");
        }

        relay.NavigateTo("repository");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task NavigateToModalAsync<T>(NavigationParameters? parameters = null) where T : PageViewModelBase => NavigateToAsync<T>(parameters);

    /// <inheritdoc />
    public Task NavigateBackAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public Task NavigateModalBackAsync() => Task.CompletedTask;
}
