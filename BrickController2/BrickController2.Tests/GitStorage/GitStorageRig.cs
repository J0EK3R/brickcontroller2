// Test rig: real creation manager over an in-memory repository, real sync service over the fake GitHub, scripted dialogs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Serialization;
using BrickController2.GitStorage.Settings;
using BrickController2.GitStorage.Sync;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Tests.GitStorage;

/// <summary>In-memory creation database: assigns ids and keeps the parent links, nothing else.</summary>
public sealed class FakeCreationRepository : ICreationRepository
{
    private int _next;

    public Task<List<Creation>> GetCreationsAsync() => Task.FromResult(new List<Creation>());
    public Task<List<Sequence>> GetSequencesAsync() => Task.FromResult(new List<Sequence>());
    public Task InsertCreationAsync(Creation creation) { creation.Id = ++_next; return Task.CompletedTask; }
    public Task UpdateCreationAsync(Creation creation) => Task.CompletedTask;
    public Task DeleteCreationAsync(Creation creation) => Task.CompletedTask;
    public Task InsertControllerProfileAsync(Creation creation, ControllerProfile controllerProfile) { controllerProfile.Id = ++_next; creation.ControllerProfiles.Add(controllerProfile); return Task.CompletedTask; }
    public Task UpdateControllerProfileAsync(ControllerProfile controllerProfile) => Task.CompletedTask;
    public Task DeleteControllerProfileAsync(ControllerProfile controllerProfile) => Task.CompletedTask;
    public Task InsertControllerEventAsync(ControllerProfile controllerProfile, ControllerEvent controllerEvent) { controllerEvent.Id = ++_next; controllerProfile.ControllerEvents.Add(controllerEvent); return Task.CompletedTask; }
    public Task UpdateControllerEventAsync(ControllerEvent controllerEvent) => Task.CompletedTask;
    public Task DeleteControllerEventAsync(ControllerEvent controllerEvent) => Task.CompletedTask;
    public Task InsertControllerActionAsync(ControllerEvent controllerEvent, ControllerAction controllerAction) { controllerAction.Id = ++_next; controllerEvent.ControllerActions.Add(controllerAction); return Task.CompletedTask; }
    public Task UpdateControllerActionAsync(ControllerAction controllerAction) => Task.CompletedTask;
    public Task DeleteControllerActionAsync(ControllerAction controllerAction) => Task.CompletedTask;
    public Task InsertSequenceAsync(Sequence sequence) { sequence.Id = ++_next; return Task.CompletedTask; }
    public Task UpdateSequenceAsync(Sequence sequence) => Task.CompletedTask;
    public Task DeleteSequenceAsync(Sequence sequence) => Task.CompletedTask;
}

/// <summary>Dictionary based preferences.</summary>
public sealed class FakePreferences : IPreferencesService
{
    private readonly Dictionary<string, object> _values = new();
    public bool ContainsKey(string key, string? section = null) => _values.ContainsKey(section + "/" + key);
    public T Get<T>(string key, string? section = null) where T : notnull => (T)_values[section + "/" + key];
    public T Get<T>(string key, T defaultValue, string? section = null) where T : notnull => _values.TryGetValue(section + "/" + key, out var v) ? (T)v : defaultValue;
    public void Set<T>(string key, T value, string? section = null) where T : notnull => _values[section + "/" + key] = value;
    public IEnumerable<string> AllValues => _values.Values.Select(v => v.ToString() ?? string.Empty);
}

/// <summary>Secret store in memory.</summary>
public sealed class FakeSecretStore : IGitSecretStore
{
    public GitCredentials? Value { get; set; }
    public bool IsEncrypted => true;
    public Task<GitCredentials?> LoadAsync() => Task.FromResult(Value);
    public Task SaveAsync(GitCredentials credentials) { Value = credentials; return Task.CompletedTask; }
    public Task ClearAsync() { Value = null; return Task.CompletedTask; }
}

public sealed class FakeEnvironment : IGitStorageEnvironment
{
    public string DataDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "bc2git-" + Guid.NewGuid().ToString("N"));
}

public sealed class FakeTranslation : ITranslationService
{
    public string Translate(string key) => key;
    public string Translate(string key, string extra) => key + extra;
    public string Translate(string key, Exception ex) => key + ex.Message;
}

/// <summary>Dialogs that answer from queues and record what the user would have seen.</summary>
public sealed class ScriptedDialogs : IDialogService
{
    public Queue<bool> Questions { get; } = new();
    public Queue<string> Picks { get; } = new();
    public Queue<string?> Inputs { get; } = new();
    public List<string> Messages { get; } = new();
    public List<string> QuestionTexts { get; } = new();
    public List<string> SelectionOptions { get; } = new();
    public bool DialogServerAvailable { get; set; } = true;

    /// <summary>The thread that plays the UI thread; when set, every dialog call from another thread is a recorded violation.</summary>
    public FakeUiThread? Ui { get; set; }

    /// <summary>Dialog calls that came from the wrong thread or while another dialog was open (the real host has one view for all).</summary>
    public List<string> Violations { get; } = new();

    /// <summary>Progress dialogs shown so far.</summary>
    public int ProgressShown { get; private set; }

    /// <summary>Progress dialog numbers (1-based) whose Cancel button was pressed right after the step finished.</summary>
    public HashSet<int> CancelAfterStep { get; } = new();

    private int _progressOpen;
    private CancellationTokenSource? _currentProgress;

    public bool IsDialogOpen => _progressOpen > 0;

    /// <summary>The user presses Cancel of the progress dialog that is open now.</summary>
    public void CancelCurrentProgress() => _currentProgress?.Cancel();

    // The real dialogs set view properties: wrong thread = exception; a second dialog while one is open is hidden again
    // when the first one closes.
    private void Check(string what, bool needsFreeHost)
    {
        if (Ui is not null && !Ui.IsCurrent)
        {
            Violations.Add(what + ": not on the UI thread");
        }

        if (needsFreeHost && _progressOpen > 0)
        {
            Violations.Add(what + ": shown while the progress dialog is open");
        }
    }

    public Task ShowMessageBoxAsync(string title, string message, string buttonText, CancellationToken token)
    {
        Check("message box", true);
        Messages.Add(message);
        return Task.CompletedTask;
    }

    /// <summary>True: a question dialog fails like a view that cannot be touched.</summary>
    public bool FailQuestions { get; set; }

    public Task<bool> ShowQuestionDialogAsync(string title, string message, string positiveButtonText, string negativeButtonText, CancellationToken token)
    {
        if (FailQuestions)
        {
            throw new InvalidOperationException("The dialog view cannot be shown.");
        }

        Check("question", true);
        QuestionTexts.Add(message);
        return Task.FromResult(Questions.Count > 0 && Questions.Dequeue());
    }

    public Task<InputDialogResult> ShowInputDialogAsync(string initialValue, string placeHolder, string positiveButtonText, string negativeButtonText, KeyboardType keyboardType, Predicate<string> valuePredicate, CancellationToken token)
    {
        var input = Inputs.Count > 0 ? Inputs.Dequeue() : null;
        return Task.FromResult(new InputDialogResult(input is not null, input ?? string.Empty));
    }

    public Task<SelectionDialogResult<T>> ShowSelectionDialogAsync<T>(IEnumerable<T> items, string title, string cancelButtonText, CancellationToken token) where T : notnull
    {
        Check("selection", true);
        var list = items.ToList();
        SelectionOptions.AddRange(list.Select(i => i.ToString() ?? string.Empty));
        if (Picks.Count == 0)
        {
            return Task.FromResult(new SelectionDialogResult<T>(false, list[0]));
        }

        var pick = Picks.Dequeue();
        return Task.FromResult(new SelectionDialogResult<T>(true, list.First(i => (i.ToString() ?? string.Empty).Contains(pick, StringComparison.OrdinalIgnoreCase))));
    }

    public async Task<ProgressDialogResult> ShowProgressDialogAsync(bool isDeterministic, Func<IProgressDialog, CancellationToken, Task> action, string title, string? message = null, string? cancelButtonText = null, CancellationToken token = default)
    {
        Check("progress", false);
        var number = ++ProgressShown;
        var cancelled = false;
        if (DialogServerAvailable)
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            _currentProgress = source;
            _progressOpen++;
            try
            {
                await action(new NoProgress(), source.Token);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _progressOpen--;
                _currentProgress = null;
            }

            cancelled = source.IsCancellationRequested || CancelAfterStep.Contains(number);
        }

        return new ProgressDialogResult(cancelled);
    }

    public Task<GameControllerEventDialogResult> ShowGameControllerEventDialogAsync(string title, string message, string cancelButtonText, CancellationToken token, Func<InputDeviceEventType, string, bool>? eventFilter = null)
        => throw new NotSupportedException();

    private sealed class NoProgress : IProgressDialog
    {
        public string Title { set { } }
        public string Message { set { } }
        public int Percent { get; set; }
    }
}

/// <summary>Everything wired together like the module does, with fakes at the edges.</summary>
public sealed class GitStorageRig
{
    public GitStorageRig(bool signedIn = true, bool configured = true, FakeUiThread? ui = null, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        Dialogs.Ui = ui;
        Server = new FakeGitHubServer();
        Settings = new GitStorageSettings(Preferences);
        if (configured)
        {
            Settings.Repository = new RepoRef("o", "r");
        }

        Secrets.Value = signedIn ? new GitCredentials(GitLoginKind.AccessToken, FakeGitHubServer.Token) : null;
        Texts = new GitStorageTexts(() => CultureInfo.InvariantCulture);
        Manager = new CreationManager(new FakeCreationRepository());
        Serializer = new ItemSerializer(new SharingManager<Creation>(), new SharingManager<Sequence>());
        States = new SyncStateStore(Environment);
        var tokens = new GitTokenProvider(Secrets);
        Client = new GitHubClient(new HttpClient(Server) { BaseAddress = GitHubClient.BaseAddress }, tokens.GetAccessTokenAsync, retryDelay: TimeSpan.Zero);
        Service = new GitSyncService(Settings, Client, tokens, Manager, Serializer, States, Dialogs, new FakeTranslation(), Texts, new GitHubErrorExplainer(Texts), TimeProvider.System, ui is null ? null : new RecordingSignInPlatform(ui), logger);
        if (ui is not null)
        {
            Service.Changed += (_, _) =>
            {
                if (!ui.IsCurrent)
                {
                    UiViolations.Add("Changed raised off the UI thread");
                }
            };
        }
    }

    public FakeGitHubServer Server { get; }
    public FakePreferences Preferences { get; } = new();
    public FakeSecretStore Secrets { get; } = new();
    public FakeEnvironment Environment { get; } = new();
    public GitStorageSettings Settings { get; }
    public GitStorageTexts Texts { get; }
    public CreationManager Manager { get; }
    public ItemSerializer Serializer { get; }
    public SyncStateStore States { get; }
    public ScriptedDialogs Dialogs { get; } = new();

    /// <summary>Problems seen by the fake UI: listeners told from the wrong thread.</summary>
    public List<string> UiViolations { get; } = new();
    public GitHubClient Client { get; }
    public GitSyncService Service { get; }

    public const string Repo = "o/r@main";

    /// <summary>Creates a creation with one profile, one event and one action (a realistic payload).</summary>
    public async Task<Creation> AddCreationAsync(string name, string sequenceName = "")
    {
        var creation = new Creation { Name = name };
        var profile = new ControllerProfile { Name = "Default" };
        var controllerEvent = new ControllerEvent { ControllerId = "pad", EventCode = "A" };
        var action = new ControllerAction { DeviceId = "dev-1", Channel = 1, MaxOutputPercent = 80 };
        if (sequenceName.Length > 0)
        {
            action.SequenceName = sequenceName;
            action.ButtonType = ControllerButtonType.Sequence;
        }

        controllerEvent.ControllerActions.Add(action);
        profile.ControllerEvents.Add(controllerEvent);
        creation.ControllerProfiles.Add(profile);
        await Manager.ImportCreationAsync(creation);
        return creation;
    }

    public async Task<Sequence> AddSequenceAsync(string name, params (float Value, int Duration)[] points)
    {
        var sequence = await Manager.AddSequenceAsync(name);
        await Manager.UpdateSequenceAsync(sequence, name, false, true, points.Select(p => new SequenceControlPoint { Value = p.Value, DurationMs = p.Duration }).ToList());
        return sequence;
    }

    /// <summary>Fresh local hashes and a first repository read, so badges can be shown.</summary>
    public async Task RefreshAsync() => await Service.RefreshAsync(default);

    public string BadgeOf(IShareable item) => Service.GetBadge(item);
}
