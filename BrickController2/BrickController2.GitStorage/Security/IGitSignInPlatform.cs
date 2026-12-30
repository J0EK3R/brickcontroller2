// Platform seam of the sign-in dialog: clipboard and browser.
using System;
using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;

namespace BrickController2.GitStorage.Security;

/// <summary>
/// What the sign-in needs from the platform. Failures are ignored: the user can always type the code by hand.
/// </summary>
public interface IGitSignInPlatform
{
    /// <summary>
    /// Copies the user code to the clipboard and opens the verification page in the system browser.
    /// </summary>
    /// <param name="userCode">The code the user has to enter.</param>
    /// <param name="verificationUri">The page where it is entered.</param>
    Task CopyAndOpenAsync(string userCode, string verificationUri);

    /// <summary>
    /// Runs an action on the thread that owns the dialogs and views. The dialogs close themselves in the callback of a
    /// cancellation token, and that callback touches views on whatever thread cancels the token: a token that is cancelled from
    /// a pool thread (the poll finishing) has to be cancelled through this method.
    /// </summary>
    /// <param name="action">What to run.</param>
    Task RunOnUiThreadAsync(Action action);

    /// <summary>
    /// Runs asynchronous work on the thread that owns the dialogs and views (it keeps running there after its first await).
    /// </summary>
    /// <param name="action">What to run.</param>
    Task RunOnUiThreadAsync(Func<Task> action);
}

/// <summary>
/// MAUI Essentials implementation (Clipboard + Launcher).
/// </summary>
public sealed class MauiGitSignInPlatform : IGitSignInPlatform
{
    /// <inheritdoc />
    public async Task CopyAndOpenAsync(string userCode, string verificationUri)
    {
        try
        {
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                await Clipboard.SetTextAsync(userCode);
                await Launcher.OpenAsync(new Uri(verificationUri));
            });
        }
        catch (Exception)
        {
            // no clipboard or browser here: the code is still shown on screen
        }
    }

    /// <inheritdoc />
    public Task RunOnUiThreadAsync(Action action) => MainThread.InvokeOnMainThreadAsync(action);

    /// <inheritdoc />
    public Task RunOnUiThreadAsync(Func<Task> action) => MainThread.InvokeOnMainThreadAsync(action);
}
