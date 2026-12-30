// Tests of the "Sign in with GitHub" flow of the login row: polling starts when the code is shown, survives the page going
// away (the browser opens), retries network errors until the code expires, and the dialogs close by themselves.
#pragma warning disable xUnit1051 // in-memory tests
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Settings;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.UI.Services.Dialog;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.GitStorage;

/// <summary>
/// One dedicated thread that plays the UI thread. The real dialogs close themselves in the callback of a cancellation token and
/// touch views there, which only works on the UI thread; <see cref="IsCurrent"/> lets the fake dialogs check that.
/// </summary>
public sealed class FakeUiThread : IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public FakeUiThread()
    {
        _thread = new Thread(() =>
        {
            // like the MAUI main thread: continuations of awaits that started here come back here
            SynchronizationContext.SetSynchronizationContext(new QueueContext(this));
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }) { IsBackground = true, Name = "fake UI thread" };
        _thread.Start();
    }

    public bool IsCurrent => Thread.CurrentThread == _thread;

    /// <summary>Runs the action on the UI thread and completes when it ran (faults when it threw).</summary>
    public Task InvokeAsync(Action action)
        => InvokeAsync(() =>
        {
            action();
            return Task.CompletedTask;
        });

    /// <summary>Runs asynchronous work on the UI thread; completes when the work completes.</summary>
    public Task InvokeAsync(Func<Task> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // the item counts as pending until the work has COMPLETED, not only until its first await
        var queued = TryQueue(async () =>
        {
            try
            {
                await work();
                done.SetResult();
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        });
        if (!queued)
        {
            done.SetException(new ObjectDisposedException(nameof(FakeUiThread)));
        }

        return done.Task;
    }

    /// <summary>
    /// Waits (bounded) until the work that is already queued has run, then stops the thread. The sign-in finishes some work
    /// fire-and-forget (the dialogs are closed from a continuation of the poll), so the test body can end while the last hop to
    /// this thread, and the continuation that comes back from it, are still on their way.
    /// </summary>
    public void Dispose()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        // a run that is still executing counts as pending too: it may queue its continuation any moment
        while (Volatile.Read(ref _pending) > 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(1);
        }

        _queue.CompleteAdding();
    }

    // Number of queued or running work items; Dispose waits for it to reach zero.
    private int _pending;

    // Queues one work item; the item itself decrements the pending count when it is finished. Returns false (and takes the
    // item back from the count) when the thread was already stopped.
    private bool TryQueue(Action item)
    {
        Interlocked.Increment(ref _pending);
        try
        {
            if (_queue.TryAdd(item))
            {
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding was called: fall through to "not queued"
        }

        Interlocked.Decrement(ref _pending);
        return false;
    }

    // Posts continuations back to the UI thread queue. A continuation that arrives after Dispose belongs to work nobody waits
    // for any more (the test and its assertions are over, the fake UI thread is gone), so it is dropped instead of throwing
    // on a pool thread, which would take the whole test run down.
    private sealed class QueueContext(FakeUiThread owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => owner.TryQueue(() =>
            {
                try
                {
                    d(state);
                }
                finally
                {
                    Interlocked.Decrement(ref owner._pending);
                }
            });
    }
}

/// <summary>
/// Dialogs that behave like the real ones: a question and a progress dialog stay open until answered, cancelled by their token
/// or (progress) by the Cancel button; the test plays the user. The selection dialog picks "Sign in with GitHub".
/// </summary>
public sealed class InteractiveDialogs(FakeUiThread ui) : IDialogService
{
    private TaskCompletionSource<bool>? _question;
    private CancellationTokenSource? _progress;

    public List<string> Messages { get; } = new();
    public List<string> QuestionMessages { get; } = new();
    public int ProgressDialogsShown { get; private set; }
    public bool QuestionOpen => _question is not null;
    public bool ProgressOpen => _progress is not null;
    /// <summary>Pretends the page of the dialogs is gone (a new page instance has no open dialog).</summary>
    public bool PageGone { get; set; }

    public bool IsDialogOpen => !PageGone && (QuestionOpen || ProgressOpen);

    /// <summary>The user presses a button of the question dialog.</summary>
    public void Press(bool positive) => _question?.TrySetResult(positive);

    /// <summary>The user presses Cancel of the waiting dialog.</summary>
    public void CancelProgress() => _progress?.Cancel();

    public Task ShowMessageBoxAsync(string title, string message, string buttonText, CancellationToken token)
    {
        Messages.Add(message);
        return Task.CompletedTask;
    }

    public async Task<bool> ShowQuestionDialogAsync(string title, string message, string positiveButtonText, string negativeButtonText, CancellationToken token)
    {
        QuestionMessages.Add(message);
        var source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _question = source;
        // like Dialogs.xaml.cs: the close handler touches views, so it throws when the token is cancelled on another thread
        // and the dialog then never returns
        using (token.Register(() =>
        {
            if (!ui.IsCurrent)
            {
                throw new InvalidOperationException("Dialog closed from a thread that is not the UI thread.");
            }

            source.TrySetResult(false);
        }))
        {
            try
            {
                return await source.Task;
            }
            finally
            {
                _question = null;
            }
        }
    }

    public async Task<ProgressDialogResult> ShowProgressDialogAsync(bool isDeterministic, Func<IProgressDialog, CancellationToken, Task> action, string title, string? message = null, string? cancelButtonText = null, CancellationToken token = default)
    {
        ProgressDialogsShown++;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        _progress = source;
        try
        {
            await action(new NoProgress(), source.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _progress = null;
        }

        return new ProgressDialogResult(source.Token.IsCancellationRequested);
    }

    public Task<SelectionDialogResult<T>> ShowSelectionDialogAsync<T>(IEnumerable<T> items, string title, string cancelButtonText, CancellationToken token) where T : notnull
    {
        var list = items.ToList();
        return Task.FromResult(new SelectionDialogResult<T>(true, list.First(i => (i.ToString() ?? string.Empty).StartsWith("Sign in", StringComparison.Ordinal))));
    }

    public Task<InputDialogResult> ShowInputDialogAsync(string initialValue, string placeHolder, string positiveButtonText, string negativeButtonText, KeyboardType keyboardType, Predicate<string> valuePredicate, CancellationToken token)
        => throw new NotSupportedException();

    public Task<GameControllerEventDialogResult> ShowGameControllerEventDialogAsync(string title, string message, string cancelButtonText, CancellationToken token, Func<InputDeviceEventType, string, bool>? eventFilter = null)
        => throw new NotSupportedException();

    private sealed class NoProgress : IProgressDialog
    {
        public string Title { set { } }
        public string Message { set { } }
        public int Percent { get; set; }
    }
}

/// <summary>Records what the sign-in asked of the platform.</summary>
public sealed class RecordingSignInPlatform(FakeUiThread ui) : IGitSignInPlatform
{
    private readonly List<string> _opened = new();

    /// <summary>The codes the browser was opened for (a copy: the sign-in writes from pool threads).</summary>
    public List<string> Opened
    {
        get
        {
            lock (_opened)
            {
                return _opened.ToList();
            }
        }
    }

    /// <summary>How often the browser was opened so far.</summary>
    public int OpenedCount => Opened.Count;

    public Task CopyAndOpenAsync(string userCode, string verificationUri)
    {
        lock (_opened)
        {
            _opened.Add(userCode);
        }

        return Task.CompletedTask;
    }

    /// <summary>True: the hop to the UI thread fails (a UI error).</summary>
    public bool FailUiCalls { get; set; }

    public Task RunOnUiThreadAsync(Action action) => FailUiCalls ? throw new InvalidOperationException("UI error") : Hop(() => ui.InvokeAsync(action), action);

    public Task RunOnUiThreadAsync(Func<Task> action) => FailUiCalls ? throw new InvalidOperationException("UI error") : Hop(() => ui.InvokeAsync(action), null, action);

    // Like MainThread.InvokeOnMainThreadAsync: already on the UI thread means run inline.
    private Task Hop(Func<Task> hop, Action? inline, Func<Task>? inlineAsync = null)
    {
        if (!ui.IsCurrent)
        {
            return hop();
        }

        inline?.Invoke();
        return inlineAsync?.Invoke() ?? Task.CompletedTask;
    }
}

/// <summary>github.com/login/* whose poll answers are decided by the test at the moment of the request.</summary>
public sealed class PollingAuthServer : HttpMessageHandler
{
    private int _polls;

    /// <summary>True: the user has entered the code, the next poll returns the token.</summary>
    public volatile bool Confirmed;

    /// <summary>Number of polls that fail with a network error before the others are answered.</summary>
    public int FailingPolls { get; set; }

    /// <summary>True: the request for the code fails like a phone without network.</summary>
    public volatile bool CodeFails;

    public int Polls => Volatile.Read(ref _polls);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/device/code", StringComparison.Ordinal))
        {
            if (CodeFails)
            {
                throw new HttpRequestException("network down");
            }

            return Json("{\"device_code\":\"DEV\",\"user_code\":\"WDJB-MJHT\",\"verification_uri\":\"https://github.com/login/device\",\"expires_in\":900,\"interval\":1}");
        }

        var count = Interlocked.Increment(ref _polls);
        if (count <= FailingPolls)
        {
            throw new HttpRequestException("network down");
        }

        return Json(Confirmed ? "{\"access_token\":\"ghu_aaaaaaaaaaaaaaaaaaaa\"}" : "{\"error\":\"authorization_pending\"}");
    }

    private static Task<HttpResponseMessage> Json(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
}

public sealed class SignInFlowTests : IDisposable
{
    private readonly FakeUiThread _ui = new();
    private readonly GitStorageRig _rig = new(signedIn: false, configured: false);
    private readonly PollingAuthServer _server = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-29T10:00:00Z"));
    private readonly InteractiveDialogs _dialogs;
    private readonly RecordingSignInPlatform _platform;
    private readonly GitLoginSettingsItem _item;

    public SignInFlowTests()
    {
        _dialogs = new InteractiveDialogs(_ui);
        _platform = new RecordingSignInPlatform(_ui);
        // real short waits between polls; the clock only moves when a test lets the code expire
        var flow = new DeviceFlowClient(new HttpClient(_server), "Iv.test", _time, (_, token) => Task.Delay(5, token));
        _item = new GitLoginSettingsItem(_rig.Settings, _rig.Secrets, new GitTokenProvider(_rig.Secrets), flow, _platform, _rig.Service, _dialogs, new FakeTranslation(), _rig.Texts);
        _ui.InvokeAsync(_item.Attach).GetAwaiter().GetResult();
    }

    public void Dispose() => _ui.Dispose();

    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        return condition();
    }

    private Task StartSignIn() => _item.PressAsync();

    [Fact]
    public async Task Confirming_on_another_device_closes_the_code_dialog_without_any_tap()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen)).Should().BeTrue();
        _dialogs.QuestionMessages.Single().Should().Contain("WDJB-MJHT");
        (await UntilAsync(() => _server.Polls >= 2)).Should().BeTrue("polling started with the dialog, no tap needed");

        _server.Confirmed = true;
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        _rig.Secrets.Value.Should().NotBeNull();
        _rig.Secrets.Value!.Kind.Should().Be(GitLoginKind.GitHubApp);
        _dialogs.ProgressDialogsShown.Should().Be(1, "only the short 'Contacting GitHub' dialog, no waiting dialog");
        _platform.Opened.Should().BeEmpty();
        _dialogs.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task No_connection_for_the_code_request_is_reported()
    {
        _server.CodeFails = true;

        await StartSignIn().WaitAsync(TimeSpan.FromSeconds(10));

        _dialogs.Messages.Should().ContainSingle().Which.Should().Contain("No connection");
        _dialogs.IsDialogOpen.Should().BeFalse();
        _server.Polls.Should().Be(0);
    }

    [Fact]
    public async Task A_confirmed_code_is_saved_even_when_closing_the_dialogs_fails()
    {
        _platform.FailUiCalls = true;
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen)).Should().BeTrue();

        _server.Confirmed = true;

        (await UntilAsync(() => _rig.Secrets.Value is not null)).Should().BeTrue("the poll saves the login itself");
        _dialogs.QuestionOpen.Should().BeTrue("the dialog could not be closed, but nothing was lost");
        _dialogs.Press(false);
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_dialog_closes_on_the_UI_thread_when_the_code_expires()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen && _server.Polls >= 1)).Should().BeTrue();

        _time.Advance(TimeSpan.FromMinutes(16));
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        _dialogs.IsDialogOpen.Should().BeFalse();
        _dialogs.Messages.Should().ContainSingle().Which.Should().Contain("expired");
    }

    [Fact]
    public async Task The_sign_in_survives_the_page_disappearing_while_the_browser_is_open()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen)).Should().BeTrue();
        _dialogs.Press(true);
        (await UntilAsync(() => _dialogs.ProgressOpen)).Should().BeTrue();
        // the dialog is registered as open slightly BEFORE its action opens the browser (another thread), so wait for it
        (await UntilAsync(() => _platform.OpenedCount == 1)).Should().BeTrue("the browser is opened from the waiting dialog");
        _platform.Opened.Should().ContainSingle();

        await _ui.InvokeAsync(_item.Detach); // the browser is in front, the page disappears
        var pollsBefore = _server.Polls;
        (await UntilAsync(() => _server.Polls > pollsBefore + 1)).Should().BeTrue("polling goes on in the background");
        _dialogs.ProgressOpen.Should().BeTrue();

        await _ui.InvokeAsync(_item.Attach); // back in the app: the waiting dialog is still there
        _dialogs.ProgressOpen.Should().BeTrue();
        _server.Confirmed = true;
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        _rig.Secrets.Value.Should().NotBeNull();
        _dialogs.ProgressOpen.Should().BeFalse();
    }

    [Fact]
    public async Task Confirming_while_the_page_is_away_saves_the_login()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen)).Should().BeTrue();
        _dialogs.Press(true);
        (await UntilAsync(() => _dialogs.ProgressOpen)).Should().BeTrue();

        await _ui.InvokeAsync(_item.Detach);
        _server.Confirmed = true;
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        _rig.Secrets.Value.Should().NotBeNull();
    }

    [Fact]
    public async Task Network_errors_are_retried_until_GitHub_answers()
    {
        _server.FailingPolls = 4;
        _server.Confirmed = true;

        await StartSignIn().WaitAsync(TimeSpan.FromSeconds(10));

        _server.Polls.Should().BeGreaterThan(4);
        _rig.Secrets.Value.Should().NotBeNull();
        _dialogs.Messages.Should().BeEmpty("a network break is not an error message");
    }

    [Fact]
    public async Task An_expired_code_closes_the_dialog_and_says_so()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _server.Polls >= 1)).Should().BeTrue();

        _time.Advance(TimeSpan.FromMinutes(16));
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        _rig.Secrets.Value.Should().BeNull();
        _dialogs.IsDialogOpen.Should().BeFalse();
        _dialogs.Messages.Should().ContainSingle().Which.Should().Contain("expired");
    }

    [Fact]
    public async Task An_expiry_while_the_page_is_away_is_shown_when_it_is_back()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen)).Should().BeTrue();
        _dialogs.Press(true);
        (await UntilAsync(() => _dialogs.ProgressOpen)).Should().BeTrue();
        await _ui.InvokeAsync(_item.Detach);

        _time.Advance(TimeSpan.FromMinutes(16));
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        _dialogs.Messages.Should().BeEmpty("nobody could see the message");

        await _ui.InvokeAsync(_item.Attach);
        (await UntilAsync(() => _dialogs.Messages.Count == 1)).Should().BeTrue();
        _dialogs.Messages[0].Should().Contain("expired");
    }

    [Fact]
    public async Task Cancel_in_the_code_dialog_stops_the_polling()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen && _server.Polls >= 1)).Should().BeTrue();

        _dialogs.Press(false);
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        var polls = _server.Polls;
        await Task.Delay(100);
        _server.Polls.Should().Be(polls);
        _rig.Secrets.Value.Should().BeNull();
        _dialogs.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancel_in_the_waiting_dialog_stops_the_polling()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen)).Should().BeTrue();
        _dialogs.Press(true);
        (await UntilAsync(() => _dialogs.ProgressOpen)).Should().BeTrue();

        _dialogs.CancelProgress();
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        var polls = _server.Polls;
        await Task.Delay(100);
        _server.Polls.Should().Be(polls);
        _rig.Secrets.Value.Should().BeNull();
    }

    [Fact]
    public async Task Returning_to_a_page_without_the_dialog_ends_the_stale_sign_in()
    {
        var running = StartSignIn();
        (await UntilAsync(() => _dialogs.QuestionOpen && _server.Polls >= 1)).Should().BeTrue();
        await _ui.InvokeAsync(_item.Detach);
        _dialogs.PageGone = true; // the page was left for good: the next visit finds no open dialog

        await _ui.InvokeAsync(_item.Attach);
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        var polls = _server.Polls;
        await Task.Delay(100);
        _server.Polls.Should().Be(polls, "nobody is waiting for the result any more");
        _rig.Secrets.Value.Should().BeNull();
    }
}

public class SettingsValueTextTests
{
    [Theory]
    [InlineData("short", "short")]
    [InlineData("123456789", "123456789")]
    [InlineData("bc2-git-storage-test", "bc2-git-\u2026")]
    public void Long_values_are_cut_at_the_tail(string text, string expected) => GitSettingsItemBase.Shorten(text).Should().Be(expected);

    [Fact]
    public void The_repository_row_shows_the_name_on_the_button_and_the_full_name_below()
    {
        var rig = new GitStorageRig(configured: false);
        rig.Settings.Repository = new BrickController2.GitStorage.GitHub.RepoRef("J0EK3R", "bc2-git-storage-test");
        var row = new GitRepositorySettingsItem(rig.Settings, rig.Service, rig.Dialogs, new FakeTranslation(), rig.Texts);

        row.Value.Should().Be("bc2-git-\u2026");
        row.Status.Should().Be("J0EK3R/bc2-git-storage-test");
    }

    [Fact]
    public void Nothing_connected_gives_a_one_word_button_and_the_sentence_below()
    {
        var rig = new GitStorageRig(signedIn: false, configured: false);
        var row = new GitRepositorySettingsItem(rig.Settings, rig.Service, rig.Dialogs, new FakeTranslation(), rig.Texts);

        row.Value.Should().Be("None");
        row.Status.Should().Be("Not connected");
    }
}
