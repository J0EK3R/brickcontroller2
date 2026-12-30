// Tests of how the sync service behaves towards the UI: which thread asks questions and raises events, that the
// "delete it in the repository too?" question survives the core's own progress dialog, that a stale badge is refreshed by
// the action itself and what a late Cancel means. The fake dialogs fail every call from the wrong thread or while another
// dialog is open, like the single dialog host of the app.
#pragma warning disable xUnit1051 // in-memory tests
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Sync;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BrickController2.Tests.GitStorage;

public sealed class SyncUiBehaviourTests : IDisposable
{
    private const string TruckPath = "bc2/creations/Truck.bc2c.json";
    private readonly FakeUiThread _ui = new();
    private readonly ListLogger _log = new();

    public void Dispose() => _ui.Dispose();

    private GitStorageRig NewRig() => new(ui: _ui, logger: _log);

    // Runs the operation like a command of the page: started on the UI thread.
    private Task OnUi(Func<Task> work) => _ui.InvokeAsync(work);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue("the condition was not reached in time");
    }

    private async Task<Creation> UploadedTruckAsync(GitStorageRig rig)
    {
        rig.Server.Seed(("README.md", "readme\n"));
        var truck = await rig.AddCreationAsync("Truck");
        await rig.RefreshAsync();
        await OnUi(() => rig.Service.RunPrimaryActionAsync(truck, default));
        return truck;
    }

    // ---- A: requests ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_upload_does_not_read_the_repository_before_and_after_the_commit_again()
    {
        var rig = NewRig();
        rig.Server.Seed(("README.md", "readme\n"));
        var truck = await rig.AddCreationAsync("Truck");

        await OnUi(() => rig.Service.RunPrimaryActionAsync(truck, default));

        // one snapshot (ref, commit, root tree, bc2 tree) + marker blob + new tree + new commit + ref update
        rig.Server.Requests.Count(r => r.Method == "GET" && r.Path.Contains("/git/ref/")).Should().Be(1);
        rig.Server.Requests.Count.Should().BeLessThanOrEqualTo(9);
        rig.Dialogs.Violations.Should().BeEmpty();
    }

    // ---- B: the badge -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_badge_is_up_to_date_right_after_the_action_without_a_refresh()
    {
        var rig = NewRig();
        var truck = await UploadedTruckAsync(rig);

        rig.BadgeOf(truck).Should().Contain("Up to date");
    }

    [Fact]
    public async Task An_imported_item_is_up_to_date_in_the_browser_and_in_the_list_without_a_refresh()
    {
        var rig = NewRig();
        var truck = await UploadedTruckAsync(rig);
        rig.Dialogs.Questions.Enqueue(false);
        await OnUi(() => rig.Manager.DeleteCreationAsync(truck));
        await WaitUntilAsync(() => rig.Dialogs.QuestionTexts.Count == 1);
        rig.Dialogs.Messages.Clear();

        var listing = await OnUiResult(() => rig.Service.ListRepositoryAsync(default));
        var entry = listing.Creations.Should().ContainSingle().Subject;
        entry.StateText.Should().Contain("Only in repository");
        await OnUi(() => rig.Service.RunEntryActionAsync(entry, entry.Actions.First(a => a.Id == "import"), default));

        var after = await OnUiResult(() => rig.Service.ListRepositoryAsync(default));
        after.Creations.Single().StateText.Should().Contain("Up to date");
        rig.BadgeOf(rig.Manager.Creations.Single()).Should().Contain("Up to date");
    }

    [Fact]
    public async Task Items_that_arrive_after_the_first_refresh_get_their_badge_too()
    {
        // the list page asks for the refresh first and fills the list afterwards
        var rig = NewRig();
        rig.Server.Seed(("README.md", "readme\n"));
        await rig.RefreshAsync();
        var truck = await rig.AddCreationAsync("Truck");
        await OnUiResult(() => rig.Service.ListRepositoryAsync(default));

        await WaitUntilAsync(() => rig.BadgeOf(truck).Contains("Not in repository"));
    }

    private Task<T> OnUiResult<T>(Func<Task<T>> work)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = OnUi(async () => source.SetResult(await work()));
        return source.Task;
    }

    // ---- C: the delete question -------------------------------------------------------------------------------------

    [Fact]
    public async Task The_delete_question_waits_for_the_core_progress_dialog_and_still_appears()
    {
        var rig = NewRig();
        var truck = await UploadedTruckAsync(rig);
        rig.Dialogs.Questions.Enqueue(true);

        // like the core: the item is removed inside its own "Deleting" progress dialog
        await OnUi(() => rig.Dialogs.ShowProgressDialogAsync(false, async (_, _) => await rig.Manager.DeleteCreationAsync(truck), "Deleting"));
        await WaitUntilAsync(() => rig.Server.ShaOf(TruckPath) is null);

        rig.Dialogs.QuestionTexts.Should().ContainSingle().Which.Should().Contain("deleted here");
        rig.Dialogs.Violations.Should().BeEmpty();
        rig.States.Get(GitStorageRig.Repo, "bc2c:" + truck.Id).Should().BeNull("the link goes after the answer");
    }

    [Fact]
    public async Task The_delete_question_is_asked_on_the_UI_thread_even_when_the_item_is_removed_on_a_pool_thread()
    {
        var rig = NewRig();
        var truck = await UploadedTruckAsync(rig);
        rig.Dialogs.Questions.Enqueue(false);

        await Task.Run(() => rig.Manager.DeleteCreationAsync(truck));
        await WaitUntilAsync(() => rig.Dialogs.QuestionTexts.Count == 1);

        rig.Dialogs.Violations.Should().BeEmpty();
        await WaitUntilAsync(() => rig.States.Get(GitStorageRig.Repo, "bc2c:" + truck.Id) is null);
        rig.Server.ShaOf(TruckPath).Should().NotBeNull("the user kept the repository file");
    }

    [Fact]
    public async Task When_the_question_cannot_be_shown_the_link_stays_and_the_problem_is_logged()
    {
        var rig = NewRig();
        var truck = await UploadedTruckAsync(rig);
        rig.Dialogs.FailQuestions = true;

        await OnUi(() => rig.Manager.DeleteCreationAsync(truck));
        await WaitUntilAsync(() => _log.Warnings.Count > 0);

        rig.States.Get(GitStorageRig.Repo, "bc2c:" + truck.Id).Should().NotBeNull();
        _log.Warnings.Single().Should().Contain("Truck");
        rig.Server.ShaOf(TruckPath).Should().NotBeNull();
    }

    // ---- events --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Changed_is_raised_on_the_UI_thread_whichever_thread_changed_something()
    {
        var rig = NewRig();
        await rig.AddCreationAsync("Truck");

        await Task.Run(() => rig.Service.RefreshAsync(default));
        await Task.Run(() => rig.Service.ConfigurationChangedAsync());
        await Task.Delay(100);

        rig.UiViolations.Should().BeEmpty();
    }

    // ---- D: cancel ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_cancel_that_comes_after_the_commit_is_reported_and_the_item_is_linked()
    {
        // first a normal run to learn how many dialogs an upload opens: the commit is the last one
        var probe = NewRig();
        await UploadedTruckAsync(probe);
        var last = probe.Dialogs.ProgressShown;

        var rig = NewRig();
        rig.Dialogs.CancelAfterStep.Add(last);
        var truck = await UploadedTruckAsync(rig);

        rig.Server.ShaOf(TruckPath).Should().NotBeNull();
        rig.BadgeOf(truck).Should().Contain("Up to date");
        rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("too late");
    }

    [Fact]
    public async Task A_cancel_while_the_ref_update_is_in_flight_finds_the_finished_commit()
    {
        var rig = NewRig();
        rig.Server.Seed(("README.md", "readme\n"));
        var truck = await rig.AddCreationAsync("Truck");
        await rig.RefreshAsync();
        rig.Server.AfterRefPatch = rig.Dialogs.CancelCurrentProgress;

        await OnUi(() => rig.Service.RunPrimaryActionAsync(truck, default));

        rig.Server.ShaOf(TruckPath).Should().NotBeNull();
        rig.BadgeOf(truck).Should().Contain("Up to date");
        rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("too late");
    }

    [Fact]
    public async Task A_cancel_in_the_commit_before_the_ref_update_costs_one_extra_request_and_changes_nothing()
    {
        var rig = NewRig();
        rig.Server.Seed(("README.md", "readme\n"));
        var truck = await rig.AddCreationAsync("Truck");
        await rig.RefreshAsync();
        rig.Server.OnRequest = (method, path) =>
        {
            if (method == "POST" && path.EndsWith("/git/commits", StringComparison.Ordinal))
            {
                rig.Dialogs.CancelCurrentProgress();
                throw new System.IO.IOException("Canceled");
            }
        };

        await OnUi(() => rig.Service.RunPrimaryActionAsync(truck, default));

        rig.Server.ShaOf(TruckPath).Should().BeNull();
        rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Cancelled");
        var after = rig.Server.Requests.SkipWhile(r => !(r.Method == "POST" && r.Path.EndsWith("/git/trees", StringComparison.Ordinal))).ToList();
        after.Count(r => r.Method == "GET").Should().Be(1, "the check after the cancel is the head only");
    }

    [Fact]
    public async Task A_cancel_before_anything_was_written_says_so_and_changes_nothing()
    {
        var rig = NewRig();
        rig.Server.Seed(("README.md", "readme\n"));
        var truck = await rig.AddCreationAsync("Truck");
        rig.Dialogs.CancelAfterStep.Add(1);

        await OnUi(() => rig.Service.RunPrimaryActionAsync(truck, default));

        rig.Server.ShaOf(TruckPath).Should().BeNull();
        rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Cancelled");
    }

    [Fact]
    public async Task A_step_that_fails_because_of_the_cancel_is_reported_as_a_cancel_not_as_a_connection_problem()
    {
        var rig = NewRig();
        rig.Server.Seed(("README.md", "readme\n"));
        var truck = await rig.AddCreationAsync("Truck");
        await rig.RefreshAsync();

        // the user presses Cancel and the HTTP stack answers with a plain failure instead of OperationCanceledException
        rig.Server.OnRequest = (method, path) =>
        {
            if (method == "GET" && path.Contains("/git/commits/", StringComparison.Ordinal))
            {
                rig.Dialogs.CancelCurrentProgress();
                throw new System.IO.IOException("Canceled");
            }
        };
        await OnUi(() => rig.Service.RunPrimaryActionAsync(truck, default));

        rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Cancelled").And.NotContain("No connection");
    }

    [Fact]
    public async Task A_cancel_during_an_import_imports_nothing_and_says_so()
    {
        var rig = NewRig();
        var truck = await UploadedTruckAsync(rig);
        rig.Dialogs.Questions.Enqueue(false);
        await OnUi(() => rig.Manager.DeleteCreationAsync(truck));
        await WaitUntilAsync(() => rig.Dialogs.QuestionTexts.Count == 1);
        rig.Dialogs.Messages.Clear();
        var listing = await OnUiResult(() => rig.Service.ListRepositoryAsync(default));
        var entry = listing.Creations.Single();
        var before = rig.Dialogs.ProgressShown;

        // the cancel hits the download of the file (the last dialog of the import)
        rig.Dialogs.CancelAfterStep.Add(before + 2);
        await OnUi(() => rig.Service.RunEntryActionAsync(entry, entry.Actions.First(a => a.Id == "import"), default));

        rig.Manager.Creations.Should().BeEmpty();
        rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Cancelled");
    }
}

/// <summary>Collects warnings.</summary>
public sealed class ListLogger : ILogger
{
    public List<string> Warnings { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= LogLevel.Warning)
        {
            Warnings.Add(formatter(state, exception));
        }
    }
}
