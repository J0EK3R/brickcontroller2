// Settings row "Login": access token, "Sign in with GitHub" or disconnect.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Sync;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;
using Microsoft.Extensions.Logging;

namespace BrickController2.GitStorage.Settings;

/// <summary>
/// The login row. Login A pastes a fine-grained access token; login B is the device flow of the GitHub App (offered
/// only while <see cref="GitHubAppDefaults.IsConfigured"/>). "Disconnect" removes the credentials and the repository
/// settings; the local items and the sync state stay.
/// </summary>
public sealed class GitLoginSettingsItem : GitSettingsItemBase
{
    private readonly GitStorageSettings _settings;
    private readonly IGitSecretStore _secrets;
    private readonly GitTokenProvider _tokens;
    private readonly DeviceFlowClient _flow;
    private readonly IGitSignInPlatform _platform;
    private readonly GitSyncService _service;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _coreTexts;
    private GitCredentials? _credentials;
    private readonly ILogger? _logger;
    private CancellationTokenSource? _signInSource;
    private string? _pendingMessage;
    private bool _attached;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">Repository settings.</param>
    /// <param name="secrets">Credential storage.</param>
    /// <param name="tokens">Credentials access.</param>
    /// <param name="flow">Device flow client of the GitHub App.</param>
    /// <param name="platform">Clipboard and browser.</param>
    /// <param name="service">Sync service.</param>
    /// <param name="dialogs">Dialogs.</param>
    /// <param name="coreTexts">Core translations.</param>
    /// <param name="texts">Module texts.</param>
    /// <param name="logger">Optional log (never receives tokens).</param>
    public GitLoginSettingsItem(
        GitStorageSettings settings,
        IGitSecretStore secrets,
        GitTokenProvider tokens,
        DeviceFlowClient flow,
        IGitSignInPlatform platform,
        GitSyncService service,
        IDialogService dialogs,
        ITranslationService coreTexts,
        GitStorageTexts texts,
        ILogger? logger = null)
        : base(service, texts)
    {
        _settings = settings;
        _secrets = secrets;
        _tokens = tokens;
        _flow = flow;
        _platform = platform;
        _service = service;
        _dialogs = dialogs;
        _coreTexts = coreTexts;
        _logger = logger;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("Login");

    /// <inheritdoc />
    public override int Order => 202;

    /// <inheritdoc />
    public override string Value => _credentials?.Kind switch
    {
        GitLoginKind.AccessToken => Texts.Get("Token"),
        GitLoginKind.GitHubApp => Texts.Get("GitHub"),
        _ => Texts.Get("None"),
    };

    /// <inheritdoc />
    public override string Status => _credentials is null
        ? Texts.Get("Not signed in")
        : _secrets.IsEncrypted ? string.Empty : Texts.Get("Stored without encryption on this device.");

    /// <inheritdoc />
    public override void Attach()
    {
        base.Attach();
        _attached = true;
        if (_signInSource is not null && !_dialogs.IsDialogOpen)
        {
            // the sign-in dialog is not on this page any more (the page was left for good): do not poll for nobody
            _signInSource.Cancel();
        }

        if (_pendingMessage is { } message)
        {
            _pendingMessage = null;
            _ = RunSafeAsync(() => ShowAsync(message));
        }

        _ = LoadAsync();
    }

    /// <inheritdoc />
    public override void Detach()
    {
        _attached = false;
        base.Detach();
    }

    /// <inheritdoc />
    protected override Task OnPressedAsync() => RunSafeAsync(async () =>
    {
        var choices = new List<LoginChoice>();
        if (GitHubAppDefaults.IsConfigured)
        {
            choices.Add(new LoginChoice(LoginAction.SignIn, Texts.Get("Sign in with GitHub")));
        }

        choices.Add(new LoginChoice(LoginAction.Token, Texts.Get("Use an access token")));
        if (_credentials is not null || _settings.Repository is not null)
        {
            choices.Add(new LoginChoice(LoginAction.Disconnect, Texts.Get("Disconnect (remove login and repository)")));
        }

        var result = await _dialogs.ShowSelectionDialogAsync(choices, Texts.Get("Login"), _coreTexts.Translate("Cancel"), DisappearingToken);
        if (!result.IsOk)
        {
            return;
        }

        switch (result.SelectedItem.Action)
        {
            case LoginAction.SignIn:
                await SignInAsync();
                break;
            case LoginAction.Token:
                await EnterTokenAsync();
                break;
            case LoginAction.Disconnect:
                await _secrets.ClearAsync();
                _settings.Clear();
                await FinishAsync();
                break;
        }
    });

    // Login A: the token is typed into an input dialog; a classic token is accepted only after a warning.
    private async Task EnterTokenAsync()
    {
        var result = await _dialogs.ShowInputDialogAsync(
            string.Empty,
            Texts.Get("Fine-grained access token"),
            _coreTexts.Translate("Ok"),
            _coreTexts.Translate("Cancel"),
            KeyboardType.Text,
            text => text.Trim().Length == 0 || LooksLikeToken(text.Trim()),
            DisappearingToken);
        if (!result.IsOk || result.Result.Trim().Length == 0)
        {
            return;
        }

        var credentials = new GitCredentials(GitLoginKind.AccessToken, result.Result.Trim());
        if (credentials.IsClassicToken && !await _dialogs.ShowQuestionDialogAsync(
                _coreTexts.Translate("Warning"),
                Texts.Get("A classic token can do far more than needed. A fine-grained token for this repository only is safer. Use it anyway?"),
                _coreTexts.Translate("Yes"),
                _coreTexts.Translate("No"),
                DisappearingToken))
        {
            return;
        }

        await _secrets.SaveAsync(credentials);
        await FinishAsync();
    }

    // Login B. The code is requested, shown at once and polled from that moment on: it does not matter whether the user taps the
    // button, enters the code on another computer, or switches to the browser of this phone and back. The flow has its own token:
    // the page disappears whenever the browser opens (and the app goes to the background), which must not end the sign-in. Only
    // Cancel, expiry, a refusal on GitHub or a stale dialog (see Attach) end it.
    private async Task SignInAsync()
    {
        if (_signInSource is not null)
        {
            // a flow is still running: the dialog of an earlier visit is gone (a dialog in front of this row cannot be pressed)
            _signInSource.Cancel();
        }

        using var flow = new CancellationTokenSource();
        _signInSource = flow;
        try
        {
            var code = await RequestCodeAsync(flow);
            if (code is null)
            {
                return;
            }

            // the login is saved by the poll task itself: whatever happens to the dialogs, a confirmed code is never lost
            var poll = Task.Run(async () =>
            {
                var credentials = await _flow.PollAsync(code, flow.Token);

                // a sign-in the user cancelled while the last poll was in flight must not log in after all
                flow.Token.ThrowIfCancellationRequested();
                await _secrets.SaveAsync(credentials);
                return credentials;
            });
            var outcome = await WaitForConfirmationAsync(code, poll, flow);
            if (outcome.Credentials is not null)
            {
                await FinishAsync();
            }
            else if (outcome.Failure is not null)
            {
                await ShowOrDeferAsync(ExplainFlow(outcome.Failure));
            }
        }
        catch (DeviceFlowException exception)
        {
            await ShowOrDeferAsync(ExplainFlow(exception));
        }
        finally
        {
            if (ReferenceEquals(_signInSource, flow))
            {
                _signInSource = null;
            }
        }
    }

    // Asks GitHub for the code behind a waiting dialog, so a slow or missing connection is not a dead screen. Null when the user
    // cancelled; a failure is thrown.
    private async Task<DeviceCodeInfo?> RequestCodeAsync(CancellationTokenSource flow)
    {
        DeviceCodeInfo? code = null;
        DeviceFlowException? failure = null;
        await _dialogs.ShowProgressDialogAsync(
            false,
            async (_, token) =>
            {
                try
                {
                    code = await _flow.StartAsync(token);
                }
                catch (DeviceFlowException exception)
                {
                    failure = exception;
                }
            },
            Texts.Get("Sign in with GitHub"),
            Texts.Get("Contacting GitHub..."),
            _coreTexts.Translate("Cancel"),
            flow.Token);

        return failure is null ? code : throw failure;
    }

    // Shows the code (question dialog with an optional "open GitHub" button) and then, if the button was used, the waiting
    // dialog. Both close by themselves when the poll finishes. The waiting dialog is shown BEFORE the browser opens, because
    // the page (and with it the dialog server) is unregistered as soon as the browser is in front.
    private async Task<SignInOutcome> WaitForConfirmationAsync(DeviceCodeInfo code, Task<GitCredentials> poll, CancellationTokenSource flow)
    {
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(flow.Token);
        // the poll finishes on a pool thread, the dialogs may only be closed on the UI thread (see CloseDialogsAsync)
        _ = poll.ContinueWith(_ => CloseDialogsAsync(stage), TaskScheduler.Default).Unwrap();

        var openGitHub = await _dialogs.ShowQuestionDialogAsync(
            Texts.Get("Sign in with GitHub"),
            Texts.Format("Your code: {0}", code.UserCode) + "\n" + Texts.Format("Enter it on {0}", code.VerificationUri) + "\n" + Texts.Get("This window closes by itself when GitHub has the code."),
            Texts.Get("Open"),
            _coreTexts.Translate("Cancel"),
            stage.Token);

        if (!poll.IsCompleted && openGitHub)
        {
            await _dialogs.ShowProgressDialogAsync(
                false,
                async (_, token) =>
                {
                    await _platform.CopyAndOpenAsync(code.UserCode, code.VerificationUri);
                    // the dialog's Cancel button cancels this token; the poll finishing ends the wait as well
                    await Task.WhenAny(poll, Task.Delay(Timeout.Infinite, token));
                },
                Texts.Get("Sign in with GitHub"),
                // the message has to be given here: the dialog only shows a message line that exists when it opens
                Texts.Format("Waiting for GitHub. Code: {0}", code.UserCode),
                _coreTexts.Translate("Cancel"),
                stage.Token);
        }

        if (!poll.IsCompleted)
        {
            // Cancel was pressed (or no dialog could be shown): stop polling
            flow.Cancel();
            await Task.WhenAny(poll);
            return new SignInOutcome(null, null);
        }

        try
        {
            return new SignInOutcome(await poll, null);
        }
        catch (OperationCanceledException)
        {
            return new SignInOutcome(null, null);
        }
        catch (DeviceFlowException exception)
        {
            return new SignInOutcome(null, exception);
        }
        catch (Exception exception)
        {
            // for example the secret store refused the login: say so instead of leaving the user without any result
            _logger?.LogWarning(exception, "Saving the GitHub sign-in failed");
            return new SignInOutcome(null, new DeviceFlowException(DeviceFlowFailure.Other, "The login could not be saved."));
        }
    }

    // Ends the code / waiting dialogs. Their close handlers run in the cancellation callback on the cancelling thread and touch views,
    // so the token is cancelled on the UI thread. A failure here must not hide the result: it is logged (no secrets) and the login,
    // already saved, shows up when the page is next attached.
    private async Task CloseDialogsAsync(CancellationTokenSource stage)
    {
        try
        {
            await _platform.RunOnUiThreadAsync(stage.Cancel);
        }
        catch (ObjectDisposedException)
        {
            // the dialogs are gone already
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Closing the sign-in dialogs failed");
        }
    }

    // A result message goes to the user at once, or - when the page is not on screen (browser in front) - when the page is back.
    private async Task ShowOrDeferAsync(string text)
    {
        if (_attached)
        {
            await ShowAsync(text);
        }
        else
        {
            _pendingMessage = text;
        }
    }

    private sealed record SignInOutcome(GitCredentials? Credentials, DeviceFlowException? Failure);

    private string ExplainFlow(DeviceFlowException exception) => exception.Failure switch
    {
        DeviceFlowFailure.Expired => Texts.Get("The code expired. Start the sign-in again."),
        DeviceFlowFailure.Denied => Texts.Get("The sign-in was cancelled on GitHub."),
        DeviceFlowFailure.DeviceFlowDisabled => Texts.Get("Device Flow is not enabled for the GitHub App."),
        DeviceFlowFailure.Offline => Texts.Get("No connection. Nothing was changed."),
        _ => Texts.Get("The sign-in did not work. Please try again."),
    };

    // Token shape: no spaces, plausible length (the real check is the first call to GitHub).
    internal static bool LooksLikeToken(string text) => text.Length >= 20 && text.Length <= 255 && text.IndexOf(' ') < 0;

    private async Task FinishAsync()
    {
        await _service.ConfigurationChangedAsync();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            _credentials = await _tokens.GetCredentialsAsync();
            RaiseChanged();
        }
        catch (Exception)
        {
            // keep the old text; the first call reports the real problem
        }
    }

    private Task ShowAsync(string text) => _dialogs.ShowMessageBoxAsync(Texts.GroupHeader, Redactor.Redact(text), _coreTexts.Translate("Ok"), DisappearingToken);

    private enum LoginAction
    {
        SignIn,
        Token,
        Disconnect,
    }

    private sealed record LoginChoice(LoginAction Action, string Text)
    {
        public override string ToString() => Text;
    }
}
