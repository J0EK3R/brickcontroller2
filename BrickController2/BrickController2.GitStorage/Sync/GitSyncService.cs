// Orchestrates everything the user can do with items and the repository: upload, update, resolve, delete, import.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;
using BrickController2.CreationManagement.Sync;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Qr;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Serialization;
using BrickController2.GitStorage.Settings;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BrickController2.GitStorage.Sync;

/// <summary>
/// The sync service of git storage. All git operations run one at a time (one lock). Every write is ONE commit; nothing
/// is overwritten without asking; the rest of the repository is never touched. Errors are shown in a message box and
/// leave the repository unchanged (a failure before the last step of a commit writes nothing).
/// </summary>
public sealed class GitSyncService : IItemSyncService
{
    private readonly GitStorageSettings _settings;
    private readonly IGitHubClient _github;
    private readonly GitTokenProvider _tokens;
    private readonly ICreationManager _manager;
    private readonly ItemSerializer _serializer;
    private readonly SyncStateStore _states;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _coreTexts;
    private readonly GitStorageTexts _texts;
    private readonly GitHubErrorExplainer _explainer;
    private readonly TimeProvider _time;
    private readonly IGitSignInPlatform? _platform;
    private readonly ILogger? _logger;
    private readonly QrImageService _qr;

    // one "delete it in the repository too?" question at a time
    private readonly SemaphoreSlim _removalQuestions = new(1, 1);

    // set when a cancel came after the repository was already written; shown to the user when the operation ends
    private string? _lateCancelNotice;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, LocalInfo> _local = new();
    private RepoSnapshot? _snapshot;
    private string _snapshotKey = string.Empty;
    private DateTimeOffset _snapshotAt;
    private string? _markerChecked;
    private bool _hasCredentials;
    private bool _usesApp;
    private int _suppressRemoval;
    private int _version;
    private int _localRefreshPending;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="settings">Repository and branch.</param>
    /// <param name="github">GitHub access.</param>
    /// <param name="tokens">Credentials.</param>
    /// <param name="manager">Creations and sequences.</param>
    /// <param name="serializer">File format.</param>
    /// <param name="states">Local sync state.</param>
    /// <param name="dialogs">Dialogs.</param>
    /// <param name="coreTexts">Core translations (Ok, Cancel, Yes, No, Warning, ...).</param>
    /// <param name="texts">Module texts.</param>
    /// <param name="explainer">Error texts.</param>
    /// <param name="time">Clock.</param>
    /// <param name="platform">Hop to the UI thread (null: the caller's thread is used, tests and hosts without a UI thread).</param>
    /// <param name="logger">Optional log (never receives tokens).</param>
    /// <param name="qr">Creates the QR images stored next to the items (null: a default instance).</param>
    public GitSyncService(
        GitStorageSettings settings,
        IGitHubClient github,
        GitTokenProvider tokens,
        ICreationManager manager,
        ItemSerializer serializer,
        SyncStateStore states,
        IDialogService dialogs,
        ITranslationService coreTexts,
        GitStorageTexts texts,
        GitHubErrorExplainer explainer,
        TimeProvider time,
        IGitSignInPlatform? platform = null,
        ILogger? logger = null,
        QrImageService? qr = null)
    {
        _qr = qr ?? new QrImageService();
        _platform = platform;
        _logger = logger;
        _settings = settings;
        _github = github;
        _tokens = tokens;
        _manager = manager;
        _serializer = serializer;
        _states = states;
        _dialogs = dialogs;
        _coreTexts = coreTexts;
        _texts = texts;
        _explainer = explainer;
        _time = time;

        // removing a linked item locally asks whether the repository file goes too
        _manager.Creations.CollectionChanged += OnCollectionChanged;
        _manager.Sequences.CollectionChanged += OnCollectionChanged;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool IsActive => _settings.Repository is not null && _hasCredentials;

    /// <inheritdoc />
    public int Version => _version;

    /// <inheritdoc />
    public string ActionTitle => _texts.Get("Repository");

    /// <inheritdoc />
    public string RefreshTitle => _texts.Get("Refresh");

    /// <inheritdoc />
    public string EmptyText => _texts.Get("Nothing stored yet. Use the Repository swipe action on an item.");

    /// <summary>
    /// Tells the service that repository, branch or login changed (called by the settings rows); drops cached state.
    /// </summary>
    public async Task ConfigurationChangedAsync()
    {
        _snapshot = null;
        _markerChecked = null;
        var credentials = await _tokens.GetCredentialsAsync();
        _hasCredentials = credentials is not null;
        _usesApp = credentials?.Kind == GitLoginKind.GitHubApp;
        RaiseChanged();
    }

    /// <inheritdoc />
    public string GetBadge(IShareable item)
    {
        if (!IsActive)
        {
            return string.Empty;
        }

        try
        {
            return BadgeText(Evaluate(item).State);
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }

    /// <inheritdoc />
    public async Task RefreshAsync(CancellationToken token)
    {
        var credentials = await _tokens.GetCredentialsAsync();
        _hasCredentials = credentials is not null;
        _usesApp = credentials?.Kind == GitLoginKind.GitHubApp;
        if (!IsActive)
        {
            RaiseChanged();
            return;
        }

        // local side only: serialize every item and remember its hash (no network)
        var fresh = new Dictionary<string, LocalInfo>();
        foreach (var item in _manager.Creations.Cast<IShareable>().Concat(_manager.Sequences).ToList())
        {
            fresh[ItemKinds.LinkKey(item)] = await ComputeLocalAsync(item);
        }

        lock (_local)
        {
            _local.Clear();
            foreach (var pair in fresh)
            {
                _local[pair.Key] = pair.Value;
            }
        }

        RaiseChanged();
    }

    /// <inheritdoc />
    public Task RunPrimaryActionAsync(IShareable item, CancellationToken token)
        => GuardAsync(async () =>
        {
            var context = await LoadContextAsync(allowBootstrap: true, token);
            if (context is null)
            {
                return;
            }

            var local = await ComputeLocalAsync(item);
            var evaluation = Evaluate(item, context.Snapshot, local, context.RepoKey);
            switch (evaluation.State)
            {
                case SyncState.NotInRepo:
                case SyncState.ChangedLocally:
                    await UploadAsync(context, item, local, evaluation, token);
                    break;
                case SyncState.UpToDate:
                    // identical content: remember the link so later changes are detected, then tell the user
                    await LinkAsync(context, item, evaluation.Path, local.Sha, local);
                    await AddMissingQrAsync(context, item, evaluation.Path, token);
                    break;
                case SyncState.ChangedInRepo:
                    await UpdateFromRepositoryAsync(context, item, evaluation.Path, confirm: true, token);
                    break;
                case SyncState.Conflict:
                    await ResolveConflictAsync(context, item, local, evaluation.Path, token);
                    break;
                case SyncState.DeletedInRepo:
                    await ResolveDeletedAsync(context, item, local, evaluation.Path, token);
                    break;
            }
        }, token);

    /// <inheritdoc />
    public async Task<RepositoryListing> ListRepositoryAsync(CancellationToken token)
    {
        RepositoryListing? listing = null;
        await GuardAsync(async () =>
        {
            var context = await LoadContextAsync(allowBootstrap: false, token);
            var creations = new List<RepositoryEntry>();
            var sequences = new List<RepositoryEntry>();
            if (context is not null)
            {
                foreach (var path in context.Snapshot.Files.Keys.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (RepoLayout.TryParseItemPath(path, out var kind, out var slug))
                    {
                        (kind == ItemKind.Creation ? creations : sequences).Add(await DescribeEntryAsync(context, path, slug));
                    }
                }
            }

            var repo = _settings.Repository;
            var header = repo is null
                ? string.Empty
                : _texts.Format("{0} - {1} - checked {2}", repo, context?.Branch ?? _settings.EffectiveBranch, _time.GetLocalNow().ToString("t", System.Globalization.CultureInfo.CurrentCulture));
            listing = new RepositoryListing(header, creations, sequences);
        }, token);

        return listing ?? new RepositoryListing(string.Empty, Array.Empty<RepositoryEntry>(), Array.Empty<RepositoryEntry>());
    }

    /// <inheritdoc />
    public Task RunEntryActionAsync(RepositoryEntry entry, RepositoryEntryAction action, CancellationToken token)
        => GuardAsync(async () =>
        {
            var context = await LoadContextAsync(allowBootstrap: false, token);
            if (context is null || context.Snapshot.Sha(entry.Id) is null)
            {
                await MessageAsync(_texts.Get("The file is no longer in the repository."), token);
                return;
            }

            var linked = FindLocalItem(context, entry.Id);
            switch (action.Id)
            {
                case ActionImport:
                    await ImportAsync(context, entry.Id, token);
                    break;
                case ActionUpdate when linked is not null:
                    await UpdateFromRepositoryAsync(context, linked, entry.Id, confirm: true, token);
                    break;
                case ActionResolve when linked is not null:
                    await ResolveConflictAsync(context, linked, await ComputeLocalAsync(linked), entry.Id, token);
                    break;
                case ActionDelete:
                    await DeleteInRepositoryAsync(context, entry.Id, linked, token);
                    break;
            }
        }, token);

    // ---- upload ------------------------------------------------------------------------------------------------

    // Writes the item with one commit; a precondition failure (somebody changed the file meanwhile) opens the conflict dialog.
    private async Task UploadAsync(GitContext context, IShareable item, LocalInfo local, Evaluation evaluation, CancellationToken token)
    {
        var verb = evaluation.State == SyncState.NotInRepo ? "add" : "update";
        var plan = await PlanItemChangesAsync(context, item, local, evaluation.Path, context.Snapshot.Sha(evaluation.Path));
        var outcome = await CommitAsync(context, plan.Changes, CommitMessage(verb, item), token);

        if (outcome.IsConflict)
        {
            await ResolveConflictAsync(context with { Snapshot = outcome.Snapshot }, item, local, evaluation.Path, token);
            return;
        }

        await LinkAsync(context, item, evaluation.Path, local.Sha, local);
        await ReportQrTooLargeAsync(plan, item, token);
    }

    // ---- QR image ----------------------------------------------------------------------------------------------

    // The changes of one upload: the item file (checked against what the user saw) and its QR image in the same commit.
    // The image is derived data: it is written without a precondition and only together with a changed item file (or when it
    // is missing), so an unchanged item never produces a commit just because a PNG encoder differs between platforms.
    private async Task<UploadPlan> PlanItemChangesAsync(GitContext context, IShareable item, LocalInfo local, string path, string? expectedSha)
    {
        var changes = new List<FileChange> { FileChange.Write(path, local.Text, expectedSha) };
        var qrPath = RepoLayout.QrPathFor(path);
        var tooLarge = false;
        if (qrPath is not null)
        {
            var png = await CreateQrAsync(item);
            tooLarge = png is null;
            if (png is null)
            {
                // the image of an older version would show different content: remove it in the same commit (no-op when absent)
                changes.Add(FileChange.DeleteAny(qrPath));
            }
            else if (expectedSha != local.Sha || context.Snapshot.Sha(qrPath) is null)
            {
                changes.Add(FileChange.OverwriteBytes(qrPath, png));
            }
        }

        return new UploadPlan(changes, tooLarge);
    }

    // The PNG of the share code of the item, or null when there is none (payload too large, or any failure: the image
    // must never stop the item file from being stored).
    private async Task<byte[]?> CreateQrAsync(IShareable item)
    {
        try
        {
            var payload = await _serializer.ShareTextAsync(item);
            return _qr.TryCreate(payload, out var png) ? png : null;
        }
        catch (Exception exception)
        {
            _logger?.LogInformation(exception, "Could not create the QR image of an item");
            return null;
        }
    }

    // After the commit: tells the user that no image was stored.
    private async Task ReportQrTooLargeAsync(UploadPlan plan, IShareable item, CancellationToken token)
    {
        if (plan.QrTooLarge)
        {
            await MessageAsync(_texts.Format("'{0}' was stored, but its share code is too large for a QR image.", item.Name), token);
        }
    }

    // Primary action on an up-to-date item: stores the image alone when the repository has none yet (items uploaded before
    // images existed); otherwise just says that nothing is to do. JSON and its hash stay identical, so the state stays "up to date".
    private async Task AddMissingQrAsync(GitContext context, IShareable item, string path, CancellationToken token)
    {
        var qrPath = RepoLayout.QrPathFor(path);
        if (qrPath is null || context.Snapshot.Sha(qrPath) is not null)
        {
            await MessageAsync(_texts.Get("Already up to date."), token);
            return;
        }

        var png = await CreateQrAsync(item);
        if (png is null)
        {
            await MessageAsync(_texts.Format("'{0}' is up to date, but its share code is too large for a QR image.", item.Name), token);
            return;
        }

        var outcome = await CommitAsync(context, new[] { FileChange.OverwriteBytes(qrPath, png) }, CommitMessage("add QR image for", item), token);
        await MessageAsync(_texts.Get(outcome.Committed ? "The QR image was added to the repository." : "Already up to date."), token);
    }

    // ---- conflicts ---------------------------------------------------------------------------------------------

    // Shows the three choices; nothing is overwritten before the user chose, nothing is lost in any branch.
    private async Task ResolveConflictAsync(GitContext context, IShareable item, LocalInfo local, string path, CancellationToken token)
    {
        var choices = new[]
        {
            new Choice(ConflictChoice.KeepBoth, _texts.Get("Keep both (recommended): import the repository version as a copy, then upload mine")),
            new Choice(ConflictChoice.UseMine, _texts.Get("Use mine: replace the repository file (the old content stays in the git history)")),
            new Choice(ConflictChoice.UseRepository, _texts.Get("Use the repository version: keep my version as a local backup copy")),
        };

        var result = await _dialogs.ShowSelectionDialogAsync(choices, _texts.Format("'{0}' was changed here and in the repository", item.Name), _coreTexts.Translate("Cancel"), token);
        if (!result.IsOk)
        {
            return;
        }

        var remoteSha = context.Snapshot.Sha(path);
        switch (result.SelectedItem.Id)
        {
            case ConflictChoice.KeepBoth:
                await ImportCopyAsync(context, path, _texts.Format("{0} (repository)", item.Name), token);
                await OverwriteRemoteAsync(context, item, local, path, remoteSha, token);
                break;
            case ConflictChoice.UseMine:
                await OverwriteRemoteAsync(context, item, local, path, remoteSha, token);
                break;
            case ConflictChoice.UseRepository:
                await BackupLocalAsync(item, token);
                await UpdateFromRepositoryAsync(context, item, path, confirm: false, token);
                break;
        }
    }

    // The file was removed in the repository after a sync: store it again, forget the link or delete here too.
    private async Task ResolveDeletedAsync(GitContext context, IShareable item, LocalInfo local, string path, CancellationToken token)
    {
        var choices = new[]
        {
            new Choice(ConflictChoice.UseMine, _texts.Get("Store it in the repository again")),
            new Choice(ConflictChoice.ForgetLink, _texts.Get("Keep it only on this device (forget the link)")),
            new Choice(ConflictChoice.DeleteLocal, _texts.Get("Delete it on this device too")),
        };

        var result = await _dialogs.ShowSelectionDialogAsync(choices, _texts.Format("'{0}' was deleted in the repository", item.Name), _coreTexts.Translate("Cancel"), token);
        if (!result.IsOk)
        {
            return;
        }

        switch (result.SelectedItem.Id)
        {
            case ConflictChoice.UseMine:
                await OverwriteRemoteAsync(context, item, local, path, null, token);
                break;
            case ConflictChoice.ForgetLink:
                _states.Remove(context.RepoKey, ItemKinds.LinkKey(item));
                RaiseChanged();
                break;
            case ConflictChoice.DeleteLocal:
                _states.Remove(context.RepoKey, ItemKinds.LinkKey(item));
                await DeleteLocalAsync(item);
                RaiseChanged();
                break;
        }
    }

    // Replaces (or creates) the repository file with the local version; the commit is checked against the hash the user saw.
    private async Task OverwriteRemoteAsync(GitContext context, IShareable item, LocalInfo local, string path, string? expectedSha, CancellationToken token)
    {
        var plan = await PlanItemChangesAsync(context, item, local, path, expectedSha);
        var outcome = await CommitAsync(context, plan.Changes, CommitMessage("update", item), token);
        if (outcome.IsConflict)
        {
            // it moved again while the user was deciding: ask again with the new state
            await MessageAsync(_texts.Get("The repository file changed again while you decided. Please try again."), token);
            return;
        }

        await LinkAsync(context, item, path, local.Sha, local);
        await ReportQrTooLargeAsync(plan, item, token);
    }

    // ---- update from repository --------------------------------------------------------------------------------

    // Replaces the local item with the repository version. Sequences are updated in place; creations are imported as
    // a copy first and the old one is removed only after the import worked, so a failure never loses the old item.
    private async Task UpdateFromRepositoryAsync(GitContext context, IShareable item, string path, bool confirm, CancellationToken token)
    {
        if (confirm && !await _dialogs.ShowQuestionDialogAsync(
                _coreTexts.Translate("Confirm"),
                _texts.Format("Replace '{0}' on this device with the repository version?", item.Name),
                _coreTexts.Translate("Yes"),
                _coreTexts.Translate("No"),
                token))
        {
            return;
        }

        var sha = context.Snapshot.Sha(path)!;
        var text = await DownloadTextAsync(context, sha, token);
        _suppressRemoval++;
        try
        {
            IShareable current = item;
            if (item is Sequence sequence)
            {
                var remote = _serializer.ParseSequence(text);
                var name = remote.Name == sequence.Name || await _manager.IsSequenceNameAvailableAsync(remote.Name) ? remote.Name : sequence.Name;
                await _manager.UpdateSequenceAsync(sequence, name, remote.Loop, remote.Interpolate, remote.ControlPoints.ToList());
            }
            else if (item is Creation creation)
            {
                current = await ReplaceCreationAsync(creation, _serializer.ParseCreation(text));
            }

            _states.Remove(context.RepoKey, ItemKinds.LinkKey(item));
            await LinkAsync(context, current, path, sha, null);
        }
        finally
        {
            _suppressRemoval--;
        }
    }

    private async Task<Creation> ReplaceCreationAsync(Creation old, Creation remote)
    {
        var wanted = remote.Name;
        var temp = await UniqueNameAsync(wanted + " (import)", n => _manager.IsCreationNameAvailableAsync(n));
        remote.Name = temp;
        await _manager.ImportCreationAsync(remote);
        await _manager.DeleteCreationAsync(old);
        var final = wanted == old.Name || await _manager.IsCreationNameAvailableAsync(wanted) ? wanted : old.Name;
        await _manager.RenameCreationAsync(remote, final);
        return remote;
    }

    // Keeps the local version as an unlinked copy before it is replaced.
    private async Task BackupLocalAsync(IShareable item, CancellationToken token)
    {
        var text = await _serializer.SerializeAsync(item);
        _suppressRemoval++;
        try
        {
            if (item is Creation)
            {
                var copy = _serializer.ParseCreation(text);
                copy.Name = await UniqueNameAsync(_texts.Format("{0} (local backup)", item.Name), n => _manager.IsCreationNameAvailableAsync(n));
                await _manager.ImportCreationAsync(copy);
            }
            else
            {
                var copy = _serializer.ParseSequence(text);
                copy.Name = await UniqueNameAsync(_texts.Format("{0} (local backup)", item.Name), n => _manager.IsSequenceNameAvailableAsync(n));
                await _manager.ImportSequenceAsync(copy);
            }
        }
        finally
        {
            _suppressRemoval--;
        }
    }

    // ---- import ------------------------------------------------------------------------------------------------

    // Imports a repository file as a new local item and links it.
    private async Task ImportAsync(GitContext context, string path, CancellationToken token)
    {
        var sha = context.Snapshot.Sha(path)!;
        var (item, wantedName) = await ImportItemAsync(path, await DownloadTextAsync(context, sha, token), name: null);
        await LinkAsync(context, item, path, sha, null);

        var notes = new List<string>();
        if (item is Creation creation)
        {
            var missing = creation.GetSequenceNames().Where(n => _manager.Sequences.All(s => s.Name != n)).OrderBy(n => n).ToList();
            if (missing.Count > 0)
            {
                notes.Add(_texts.Format("Sequences missing: {0}. Import them from the repository too.", string.Join(", ", missing)));
            }
        }

        if (item.Name != wantedName)
        {
            notes.Add(_texts.Format("The name was already used, the item is called '{0}' now.", item.Name));
        }

        if (notes.Count > 0)
        {
            await MessageAsync(string.Join("\n", notes), token);
        }
    }

    // Imports a copy without linking it (used by "keep both").
    private async Task ImportCopyAsync(GitContext context, string path, string name, CancellationToken token)
    {
        var sha = context.Snapshot.Sha(path)!;
        _suppressRemoval++;
        try
        {
            await ImportItemAsync(path, await DownloadTextAsync(context, sha, token), name);
        }
        finally
        {
            _suppressRemoval--;
        }
    }

    // Parses a file and inserts it; the manager renames on a name clash (it never overwrites). Returns the item and the name the file asked for.
    private async Task<(IShareable Item, string WantedName)> ImportItemAsync(string path, string text, string? name)
    {
        RepoLayout.TryParseItemPath(path, out var kind, out _);
        if (kind == ItemKind.Creation)
        {
            var creation = _serializer.ParseCreation(text);
            if (name is not null)
            {
                creation.Name = await UniqueNameAsync(name, n => _manager.IsCreationNameAvailableAsync(n));
            }

            var wanted = creation.Name;
            await _manager.ImportCreationAsync(creation);
            return (creation, wanted);
        }

        var sequence = _serializer.ParseSequence(text);
        if (name is not null)
        {
            sequence.Name = await UniqueNameAsync(name, n => _manager.IsSequenceNameAvailableAsync(n));
        }

        var wantedSequence = sequence.Name;
        await _manager.ImportSequenceAsync(sequence);
        return (sequence, wantedSequence);
    }

    // ---- delete ------------------------------------------------------------------------------------------------

    // Deletes a file in the repository (one commit); the local item stays, only its link goes.
    private async Task DeleteInRepositoryAsync(GitContext context, string path, IShareable? linked, CancellationToken token)
    {
        var name = linked?.Name ?? path;
        if (!await _dialogs.ShowQuestionDialogAsync(
                _coreTexts.Translate("Confirm"),
                _texts.Format("Delete '{0}' in the repository? It stays in the git history.", name),
                _coreTexts.Translate("Yes"),
                _coreTexts.Translate("No"),
                token))
        {
            return;
        }

        await DeleteRemoteAsync(context, path, name, context.Snapshot.Sha(path), token);
        if (linked is not null)
        {
            _states.Remove(context.RepoKey, ItemKinds.LinkKey(linked));
        }

        RaiseChanged();
    }

    // One delete commit; when the file changed since the user saw it the user is asked once more.
    private async Task DeleteRemoteAsync(GitContext context, string path, string name, string? expectedSha, CancellationToken token)
    {
        var kindWord = RepoLayout.TryParseItemPath(path, out var kind, out _) && kind == ItemKind.Sequence ? "sequence" : "creation";
        var message = $"BC2: delete {kindWord} \"{CleanName(name)}\"";
        var change = expectedSha is null ? FileChange.DeleteAny(path) : FileChange.Delete(path, expectedSha);
        var changes = WithQrDelete(path, change);
        var outcome = await CommitAsync(context, changes, message, token);
        if (outcome.IsConflict && outcome.ConflictSha is not null
            && await _dialogs.ShowQuestionDialogAsync(
                _coreTexts.Translate("Warning"),
                _texts.Format("'{0}' was changed in the repository meanwhile. Delete it anyway?", name),
                _coreTexts.Translate("Yes"),
                _coreTexts.Translate("No"),
                token))
        {
            await CommitAsync(context with { Snapshot = outcome.Snapshot }, WithQrDelete(path, FileChange.DeleteAny(path)), message, token);
        }
    }

    // The delete of an item file together with the delete of its QR image (dropped by the client when there is none).
    private static IReadOnlyList<FileChange> WithQrDelete(string path, FileChange itemDelete)
        => RepoLayout.QrPathFor(path) is { } qrPath ? new[] { itemDelete, FileChange.DeleteAny(qrPath) } : new[] { itemDelete };

    // A linked item was removed locally: ask whether the repository file goes too (never silently).
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // items that arrive (the list page loads them after it asked for the first refresh) need their local fingerprint
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Replace && _hasCredentials)
        {
            ScheduleLocalRefresh();
        }

        if (e.Action != NotifyCollectionChangedAction.Remove || e.OldItems is null || _suppressRemoval > 0 || _settings.Repository is null)
        {
            return;
        }

        foreach (var removed in e.OldItems.OfType<IShareable>().ToList())
        {
            _ = HandleLocalRemovalAsync(removed);
        }
    }

    // One local refresh a moment after the last added item (the list is filled item by item).
    private void ScheduleLocalRefresh()
    {
        if (Interlocked.Exchange(ref _localRefreshPending, 1) == 0)
        {
            _ = RefreshLocalSoonAsync();
        }
    }

    private async Task RefreshLocalSoonAsync()
    {
        try
        {
            await Task.Delay(100);
            Interlocked.Exchange(ref _localRefreshPending, 0);
            await RefreshAsync(default);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Reading the local items for the repository badges failed");
        }
    }

    // Asks on the UI thread, after the delete's own progress dialog is gone; the link is dropped only after the answer.
    private async Task HandleLocalRemovalAsync(IShareable removed)
    {
        try
        {
            var repoKey = CurrentRepoKey();
            var key = ItemKinds.LinkKey(removed);
            var link = repoKey is null ? null : _states.Get(repoKey, key);
            if (link is null)
            {
                return;
            }

            await OnUiThreadAsync(() => AskAboutRepositoryAsync(repoKey!, key, removed, link));
        }
        catch (Exception exception)
        {
            // the local delete already happened and the link stays (nothing in the repository is touched without a question)
            _logger?.LogWarning(exception, "Could not ask whether '{Name}' should be deleted in the repository too", removed.Name);
        }
    }

    // The question itself: waits for a free dialog host, asks, deletes the repository file on "yes", then forgets the link.
    private async Task AskAboutRepositoryAsync(string repoKey, string key, IShareable removed, LinkEntry link)
    {
        await _removalQuestions.WaitAsync();
        try
        {
            await WaitForFreeDialogHostAsync();
            var alsoRepository = await _dialogs.ShowQuestionDialogAsync(
                _coreTexts.Translate("Confirm"),
                _texts.Format("'{0}' was deleted here. Delete it in the repository too? It stays in the git history.", removed.Name),
                _coreTexts.Translate("Yes"),
                _coreTexts.Translate("No"),
                default);
            if (alsoRepository)
            {
                await GuardAsync(async () =>
                {
                    var context = await LoadContextAsync(allowBootstrap: false, default);
                    if (context?.Snapshot.Sha(link.Path) is { } sha)
                    {
                        await DeleteRemoteAsync(context, link.Path, removed.Name, sha, default);
                    }
                }, default);
            }

            _states.Remove(repoKey, key);
            RaiseChanged();
        }
        finally
        {
            _removalQuestions.Release();
        }
    }

    // The core shows its "Deleting" progress dialog while it removes the item, and all dialogs share one host: a question
    // opened now would be hidden again when that dialog closes. Waits (bounded) until the host is free.
    private async Task WaitForFreeDialogHostAsync()
    {
        for (var waited = 0; _dialogs.IsDialogOpen; waited += 100)
        {
            if (waited >= 60_000)
            {
                throw new TimeoutException("Another dialog stayed open.");
            }

            await Task.Delay(100);
        }
    }

    // Runs on the UI thread where the platform has one (dialogs and views only work there).
    private Task OnUiThreadAsync(Func<Task> action) => _platform is null ? action() : _platform.RunOnUiThreadAsync(action);

    // ---- context, evaluation, helpers --------------------------------------------------------------------------

    // Everything needed for one operation: repository, branch and a fresh snapshot of the head.
    private async Task<GitContext?> LoadContextAsync(bool allowBootstrap, CancellationToken token)
    {
        var repo = _settings.Repository ?? throw new InvalidOperationException(_texts.Get("Enter the repository in the settings first."));
        var branch = _settings.EffectiveBranch;
        if (branch.Length == 0)
        {
            branch = (await WithProgressAsync(t => _github.GetRepositoryAsync(repo, t), token)).DefaultBranch;
            _settings.DefaultBranch = branch;
        }

        var snapshot = await WithProgressAsync(t => _github.GetSnapshotAsync(repo, branch, t), token);
        if (snapshot is null)
        {
            if (!allowBootstrap || !await _dialogs.ShowQuestionDialogAsync(
                    _coreTexts.Translate("Confirm"),
                    _texts.Get("The repository is empty. Create the first file bc2/bc2.json?"),
                    _coreTexts.Translate("Yes"),
                    _coreTexts.Translate("No"),
                    token))
            {
                Remember(repo, branch, null);
                return null;
            }

            await WithProgressAsync(async t =>
            {
                await _github.BootstrapEmptyAsync(repo, branch, t);
                return 0;
            }, token);
            snapshot = await WithProgressAsync(t => _github.GetSnapshotAsync(repo, branch, t), token)
                       ?? throw new GitHubApiException(GitHubFailure.EmptyRepository, 409, "The repository is still empty.");
        }

        await CheckMarkerAsync(repo, snapshot, token);
        Remember(repo, branch, snapshot);
        return new GitContext(repo, branch, $"{repo}@{branch}", snapshot);
    }

    // Reads bc2/bc2.json once per version; a newer format means "needs a newer app", nothing is written.
    private async Task CheckMarkerAsync(RepoRef repo, RepoSnapshot snapshot, CancellationToken token)
    {
        var sha = snapshot.Sha(RepoLayout.MarkerPath);
        if (sha is null || sha == _markerChecked)
        {
            return;
        }

        var bytes = await WithProgressAsync(t => _github.GetBlobAsync(repo, sha, t), token);
        try
        {
            var format = (int?)JObject.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'))["format"] ?? 1;
            if (format > RepoLayout.SupportedFormat)
            {
                throw new GitHubApiException(GitHubFailure.UnsupportedFormat, 0, "format " + format);
            }
        }
        catch (Newtonsoft.Json.JsonException)
        {
            // an unreadable marker is treated like format 1: BC2 only reads its own item files
        }

        _markerChecked = sha;
    }

    private void Remember(RepoRef repo, string branch, RepoSnapshot? snapshot)
    {
        _snapshot = snapshot;
        _snapshotKey = $"{repo}@{branch}";
        _snapshotAt = _time.GetUtcNow();
        RaiseChanged();
    }

    // Commits the changes (plus the marker on the first upload); remembers the new head.
    private async Task<CommitOutcome> CommitAsync(GitContext context, IReadOnlyList<FileChange> changes, string message, CancellationToken token)
    {
        var all = changes.ToList();
        if (context.Snapshot.Sha(RepoLayout.MarkerPath) is null && changes.Any(c => !c.IsDelete))
        {
            all.Add(FileChange.Overwrite(RepoLayout.MarkerPath, RepoLayout.MarkerContent));
        }

        var run = await RunStepAsync(t => _github.CommitAsync(context.Repo, context.Branch, all, Redactor.Redact(message), t, context.Snapshot), token);
        CommitOutcome outcome;
        if (run.Completed)
        {
            // a cancel that arrives after the answer is of no use: the commit is made, so the result counts
            outcome = run.Result;
            if (run.Cancelled && outcome.Committed)
            {
                _lateCancelNotice = _texts.Get("The cancel came too late: the change is already in the repository.");
            }
        }
        else
        {
            // cancelled in flight: the ref update may or may not have reached GitHub, so look at the repository
            outcome = await RecoverCancelledCommitAsync(context, all, token);
        }

        Remember(context.Repo, context.Branch, outcome.Snapshot);
        return outcome;
    }

    // After a cancelled commit: looks at the head again (behind its own progress dialog, the user's cancel is spent) and reports
    // a commit that went through anyway as done; otherwise the cancel stands. An unmoved head (one request) means nothing was
    // written; only a moved head needs the full read to see whether it is our commit.
    private async Task<CommitOutcome> RecoverCancelledCommitAsync(GitContext context, IReadOnlyList<FileChange> changes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RepoSnapshot? actual = null;
        try
        {
            var run = await RunStepAsync(
                async t => await _github.GetHeadAsync(context.Repo, context.Branch, t) == context.Snapshot.CommitSha
                    ? null
                    : await _github.GetSnapshotAsync(context.Repo, context.Branch, t),
                token);
            actual = run.Completed ? run.Result : null;
        }
        catch (GitHubApiException exception)
        {
            _logger?.LogInformation(exception, "Could not check the repository after a cancelled commit");
        }

        var applied = actual is not null && changes.All(c => c.NewSha is { } expected
            ? actual.Sha(c.Path) == expected
            : actual.Sha(c.Path) is null);
        if (!applied)
        {
            throw new OperationCanceledException();
        }

        _lateCancelNotice = _texts.Get("The cancel came too late: the change is already in the repository.");
        return new CommitOutcome(true, null, null, actual!);
    }

    // Records that the item matches the repository file. The local fingerprint is stored with the link (computed
    // here when the caller has none), so the badge is "up to date" right away instead of "unknown" until the next refresh.
    private async Task LinkAsync(GitContext context, IShareable item, string path, string sha, LocalInfo? local)
    {
        local ??= await ComputeLocalAsync(item);
        var key = ItemKinds.LinkKey(item);
        _states.Set(context.RepoKey, key, new LinkEntry(path, sha, _time.GetUtcNow()));
        lock (_local)
        {
            _local[key] = local;
        }

        RaiseChanged();
    }

    private async Task<string> DownloadTextAsync(GitContext context, string sha, CancellationToken token)
    {
        var bytes = await WithProgressAsync(t => _github.GetBlobAsync(context.Repo, sha, t), token);
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<LocalInfo> ComputeLocalAsync(IShareable item)
    {
        var text = await _serializer.SerializeAsync(item);
        return new LocalInfo(text, ItemSerializer.BlobSha(text));
    }

    private string? CurrentRepoKey()
    {
        var repo = _settings.Repository;
        var branch = _settings.EffectiveBranch;
        return repo is null || branch.Length == 0 ? null : $"{repo}@{branch}";
    }

    // Evaluates with the cached remote state (used by badges).
    private Evaluation Evaluate(IShareable item)
    {
        LocalInfo? local;
        lock (_local)
        {
            _local.TryGetValue(ItemKinds.LinkKey(item), out local);
        }

        var repoKey = CurrentRepoKey();
        var known = _snapshot is not null && repoKey == _snapshotKey;
        return known && local is not null ? Evaluate(item, _snapshot!, local, _snapshotKey) : new Evaluation(SyncState.Unknown, string.Empty);
    }

    // The state of an item against a snapshot: the linked path wins; an unlinked item gets the planned path.
    private Evaluation Evaluate(IShareable item, RepoSnapshot snapshot, LocalInfo local, string repoKey)
    {
        var key = ItemKinds.LinkKey(item);
        var link = _states.Get(repoKey, key);
        var path = link?.Path ?? PlanPath(repoKey, item, snapshot);
        return new Evaluation(SyncStateCalculator.Compute(local.Sha, link?.BaseSha, snapshot.Sha(path), remoteKnown: true), path);
    }

    private string PlanPath(string repoKey, IShareable item, RepoSnapshot snapshot)
    {
        var key = ItemKinds.LinkKey(item);
        var others = _states.All(repoKey).Where(p => p.Key != key).Select(p => p.Value.Path);
        return RepoLayout.ChoosePath(ItemKinds.KindOf(item), item.Name, others, snapshot.Files.Keys);
    }

    // One browser row: name, state and the actions that make sense in that state.
    private async Task<RepositoryEntry> DescribeEntryAsync(GitContext context, string path, string slug)
    {
        var item = FindLocalItem(context, path);
        var actions = new List<RepositoryEntryAction>();
        string state;
        string name = slug;
        if (item is null)
        {
            state = _texts.Get("Only in repository");
            actions.Add(new RepositoryEntryAction(ActionImport, _texts.Get("Import")));
        }
        else
        {
            name = item.Name;
            var evaluation = Evaluate(item, context.Snapshot, await ComputeLocalAsync(item), context.RepoKey);
            state = BadgeText(evaluation.State);
            if (evaluation.State == SyncState.ChangedInRepo)
            {
                actions.Add(new RepositoryEntryAction(ActionUpdate, _texts.Get("Update from repository")));
            }
            else if (evaluation.State == SyncState.Conflict)
            {
                actions.Add(new RepositoryEntryAction(ActionResolve, _texts.Get("Resolve conflict")));
            }
        }

        actions.Add(new RepositoryEntryAction(ActionDelete, _texts.Get("Delete in repository")));
        return new RepositoryEntry(path, name, state, actions);
    }

    // The local item that belongs to a repository path: the linked one, else an unlinked item whose planned path it is.
    private IShareable? FindLocalItem(GitContext context, string path)
    {
        var linkedKey = _states.FindItemByPath(context.RepoKey, path);
        var all = _manager.Creations.Cast<IShareable>().Concat(_manager.Sequences).ToList();
        if (linkedKey is not null)
        {
            return all.FirstOrDefault(i => ItemKinds.LinkKey(i) == linkedKey);
        }

        var links = _states.All(context.RepoKey);
        return all.FirstOrDefault(i => !links.ContainsKey(ItemKinds.LinkKey(i)) && PlanPath(context.RepoKey, i, context.Snapshot) == path);
    }

    private string BadgeText(SyncState state) => state switch
    {
        SyncState.UpToDate => "\u2713 " + _texts.Get("Up to date"),
        SyncState.ChangedLocally => "\u2191 " + _texts.Get("Changed locally"),
        SyncState.ChangedInRepo => "\u2193 " + _texts.Get("Changed in repository"),
        SyncState.Conflict => "\u26A0 " + _texts.Get("Conflict"),
        SyncState.DeletedInRepo => "\u26A0 " + _texts.Get("Deleted in repository"),
        SyncState.NotInRepo => "\u25CB " + _texts.Get("Not in repository"),
        _ => "? " + _texts.Get("Repository state unknown"),
    };

    private async Task<string> UniqueNameAsync(string wanted, Func<string, Task<bool>> isAvailable)
    {
        var name = wanted;
        for (var i = 2; !await isAvailable(name) && i < 1000; i++)
        {
            name = $"{wanted} {i}";
        }

        return name;
    }

    private static string CommitMessage(string verb, IShareable item)
        => $"BC2: {verb} {(item is Sequence ? "sequence" : "creation")} \"{CleanName(item.Name)}\"";

    // Name only, one line, short: the commit message never carries anything else.
    private static string CleanName(string name)
    {
        var line = new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return line.Length > 80 ? line[..80] : line;
    }

    private Task MessageAsync(string text, CancellationToken token)
        => _dialogs.ShowMessageBoxAsync(_texts.GroupHeader, text, _coreTexts.Translate("Ok"), token);

    private Task DeleteLocalAsync(IShareable item)
    {
        _suppressRemoval++;
        try
        {
            return item switch
            {
                Creation creation => _manager.DeleteCreationAsync(creation),
                Sequence sequence => _manager.DeleteSequenceAsync(sequence),
                _ => Task.CompletedTask,
            };
        }
        finally
        {
            _suppressRemoval--;
        }
    }

    // Runs a network step behind a progress dialog; exceptions of the step are rethrown here, not swallowed by the dialog.
    // The dialog has a Cancel button; a cancelled step ends with OperationCanceledException (nothing is written
    // before the final ref update of a commit).
    private async Task<T> WithProgressAsync<T>(Func<CancellationToken, Task<T>> step, CancellationToken token)
    {
        var run = await RunStepAsync(step, token);
        if (run.Cancelled)
        {
            throw new OperationCanceledException();
        }

        return run.Result;
    }

    // The progress dialog around one step. A cancel is reported, not thrown, so a caller whose step may already have
    // written something can still look at the result: Completed says the step finished without error.
    private async Task<StepRun<T>> RunStepAsync<T>(Func<CancellationToken, Task<T>> step, CancellationToken token)
    {
        T result = default!;
        Exception? failure = null;
        var executed = false;
        var dialog = await _dialogs.ShowProgressDialogAsync(
            false,
            async (progress, t) =>
            {
                executed = true;
                try
                {
                    result = await step(t);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            },
            _texts.Get("Contacting GitHub..."),
            cancelButtonText: _coreTexts.Translate("Cancel"),
            token: token);

        token.ThrowIfCancellationRequested();
        if (!executed)
        {
            throw new InvalidOperationException(_texts.Get("No dialog is available right now. Open the page and try again."));
        }

        // a step that fails while the user's Cancel is pressed was killed by the cancel, whatever the platform makes of it
        // (Android's HTTP stack reports a cancelled call as an IOException "Canceled", which is not an OperationCanceledException)
        if (failure is OperationCanceledException || (failure is not null && dialog.IsCancelled))
        {
            return new StepRun<T>(default!, true, false);
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return new StepRun<T>(result, dialog.IsCancelled, true);
    }

    // Runs an operation; GitHub and format problems become a message, cancellation passes through, the lock is held.
    private async Task GuardAsync(Func<Task> operation, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await operation();
            await ShowLateCancelNoticeAsync(token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // the user pressed Cancel: say so (and what that means) instead of ending silently
            await MessageAsync(_texts.Get("Cancelled. The repository was not changed."), token);
        }
        catch (GitHubApiException exception)
        {
            await MessageAsync(_explainer.Explain(exception, _usesApp), token);
        }
        catch (InvalidOperationException exception)
        {
            await MessageAsync(Redactor.Redact(exception.Message), token);
        }
        finally
        {
            _gate.Release();
            RaiseChanged();
        }
    }

    // Tells the user that a cancel came after the repository was already written.
    private async Task ShowLateCancelNoticeAsync(CancellationToken token)
    {
        var notice = _lateCancelNotice;
        _lateCancelNotice = null;
        if (notice is not null)
        {
            await MessageAsync(notice, token);
        }
    }

    // Listeners are views and bound properties: they are told on the UI thread, whichever thread changed something.
    private void RaiseChanged()
    {
        Interlocked.Increment(ref _version);
        var handler = Changed;
        if (handler is null)
        {
            return;
        }

        if (_platform is null)
        {
            handler(this, EventArgs.Empty);
            return;
        }

        _ = NotifyOnUiThreadAsync(handler);
    }

    private async Task NotifyOnUiThreadAsync(EventHandler handler)
    {
        try
        {
            await _platform!.RunOnUiThreadAsync(() => handler(this, EventArgs.Empty));
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "A listener of the sync state failed");
        }
    }

    private const string ActionImport = "import";
    private const string ActionUpdate = "update";
    private const string ActionResolve = "resolve";
    private const string ActionDelete = "delete";

    private enum ConflictChoice
    {
        KeepBoth,
        UseMine,
        UseRepository,
        ForgetLink,
        DeleteLocal,
    }

    private sealed record Choice(ConflictChoice Id, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed record StepRun<T>(T Result, bool Cancelled, bool Completed);

    private sealed record LocalInfo(string Text, string Sha);

    // The file changes of one upload and whether the image had to be left out because the share code is too large.
    private sealed record UploadPlan(IReadOnlyList<FileChange> Changes, bool QrTooLarge);

    private sealed record Evaluation(SyncState State, string Path);

    private sealed record GitContext(RepoRef Repo, string Branch, string RepoKey, RepoSnapshot Snapshot);
}
