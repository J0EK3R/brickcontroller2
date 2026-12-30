// Flow tests of the sync service: upload, update, conflicts, delete, import, errors - real manager, fake GitHub.
#pragma warning disable xUnit1051 // everything runs against in-memory fakes
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Sync;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BrickController2.Tests.GitStorage;

public class GitSyncServiceTests
{
    private const string TruckPath = "bc2/creations/Truck.bc2c.json";
    private const string TruckQrPath = "bc2/creations/Truck.qr.png";
    private readonly GitStorageRig _rig = new();

    private void SeedForeign() => _rig.Server.Seed(("README.md", "readme\n"), ("espblocks/sample/project.json", "{}\n"));

    private async Task CheckAsync()
    {
        await _rig.Service.ListRepositoryAsync(default);
        await _rig.RefreshAsync();
    }

    private async Task<Creation> UploadedTruckAsync()
    {
        SeedForeign();
        var truck = await _rig.AddCreationAsync("Truck");
        await _rig.Service.RunPrimaryActionAsync(truck, default);
        return truck;
    }

    [Fact]
    public async Task First_upload_is_one_commit_with_marker_and_item_and_leaves_foreign_files_alone()
    {
        SeedForeign();
        var before = _rig.Server.Files.ToDictionary(f => f.Key, f => f.Value);
        var commits = _rig.Server.Commits;
        var truck = await _rig.AddCreationAsync("Truck");

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.TextOf(RepoLayout.MarkerPath).Should().Be(RepoLayout.MarkerContent);
        _rig.Server.TextOf(TruckPath).Should().StartWith("{\n  \"ct\": \"bc2c\"").And.EndWith("}\n");
        foreach (var (path, sha) in before)
        {
            _rig.Server.ShaOf(path).Should().Be(sha, path);
        }

        _rig.Server.Files.Keys.Where(k => !before.ContainsKey(k)).Should().BeEquivalentTo(new[] { RepoLayout.MarkerPath, TruckPath, TruckQrPath });
        _rig.Dialogs.Messages.Should().BeEmpty();
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Up to date");
    }

    [Fact]
    public async Task Commit_message_names_the_item_and_never_contains_a_token()
    {
        var truck = await UploadedTruckAsync();
        var commitBody = _rig.Server.Requests.Single(r => r.Path.EndsWith("/git/commits") && r.Body!.Contains("Truck")).Body!;

        JObject.Parse(commitBody)["message"]!.ToString().Should().Be("BC2: add creation \"Truck\"");
        _rig.Server.Requests.Should().OnlyContain(r => r.Body == null || !r.Body.Contains("TESTTOKEN"));
        truck.Name.Should().Be("Truck");
    }

    [Fact]
    public async Task Local_change_shows_changed_locally_and_the_next_upload_keeps_the_path()
    {
        var truck = await UploadedTruckAsync();
        await _rig.Manager.RenameCreationAsync(truck, "Big Truck");
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Changed locally");
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.Files.Keys.Should().Contain(TruckPath).And.NotContain("bc2/creations/Big Truck.bc2c.json");
        _rig.Server.TextOf(TruckPath).Should().Contain("Big Truck");
        _rig.Server.Requests.Select(r => r.Body).Where(b => b != null && b.Contains("\"message\"")).Last().Should().Contain("update creation");
    }

    [Fact]
    public async Task Up_to_date_item_says_so_and_commits_nothing()
    {
        var truck = await UploadedTruckAsync();
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits);
        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("up to date");
    }

    [Fact]
    public async Task Change_in_repository_updates_the_local_creation_after_asking()
    {
        var truck = await UploadedTruckAsync();
        var remote = _rig.Server.TextOf(TruckPath)!.Replace("\"MaxOutputPercent\": 80", "\"MaxOutputPercent\": 55");
        remote.Should().NotBe(_rig.Server.TextOf(TruckPath));
        _rig.Server.ForeignCommit(TruckPath, remote);
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Changed in repository");

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Manager.Creations.Should().ContainSingle();
        var current = _rig.Manager.Creations.Single();
        current.Name.Should().Be("Truck");
        current.ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].MaxOutputPercent.Should().Be(55);
        await CheckAsync();
        _rig.BadgeOf(current).Should().Contain("Up to date");
    }

    [Fact]
    public async Task Failed_download_keeps_the_old_creation()
    {
        var truck = await UploadedTruckAsync();
        _rig.Server.ForeignCommit(TruckPath, _rig.Server.TextOf(TruckPath)!.Replace("\"MaxOutputPercent\": 80", "\"MaxOutputPercent\": 55"));
        await CheckAsync();
        _rig.Server.FailBlobReads = true;

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Manager.Creations.Should().ContainSingle().Which.Should().BeSameAs(truck);
        _rig.Dialogs.Messages.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Existing_file_with_the_same_name_is_a_conflict_and_keep_both_loses_nothing()
    {
        SeedForeign();
        var other = await new GitStorageRig().AddCreationAsync("Truck");
        var otherText = await _rig.Serializer.SerializeAsync(other);
        _rig.Server.ForeignCommit(TruckPath, otherText.Replace("\"MaxOutputPercent\": 80", "\"MaxOutputPercent\": 10"));
        var truck = await _rig.AddCreationAsync("Truck");
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Conflict");

        _rig.Dialogs.Picks.Enqueue("Keep both");
        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Manager.Creations.Select(c => c.Name).Should().BeEquivalentTo("Truck", "Truck (repository)");
        _rig.Manager.Creations.Single(c => c.Name == "Truck (repository)").ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].MaxOutputPercent.Should().Be(10);
        _rig.Server.TextOf(TruckPath).Should().Contain("\"MaxOutputPercent\": 80", "mine was uploaded over it");
        _rig.Server.Requests.Count(r => r.Method == "PATCH").Should().Be(1);
    }

    [Fact]
    public async Task Conflict_use_repository_version_keeps_a_local_backup()
    {
        var truck = await UploadedTruckAsync();
        await _rig.Manager.RenameCreationAsync(truck, "Truck edited here");
        _rig.Server.ForeignCommit(TruckPath, _rig.Server.TextOf(TruckPath)!.Replace("\"MaxOutputPercent\": 80", "\"MaxOutputPercent\": 33"));
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Conflict");

        _rig.Dialogs.Picks.Enqueue("Use the repository version");
        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Manager.Creations.Select(c => c.Name).Should().BeEquivalentTo("Truck", "Truck edited here (local backup)");
        _rig.Manager.Creations.Single(c => c.Name == "Truck").ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].MaxOutputPercent.Should().Be(33);
    }

    [Fact]
    public async Task Conflict_use_mine_replaces_the_file_and_keeps_history()
    {
        var truck = await UploadedTruckAsync();
        await _rig.Manager.RenameCreationAsync(truck, "Mine");
        _rig.Server.ForeignCommit(TruckPath, "someone else\n");
        await CheckAsync();

        _rig.Dialogs.Picks.Enqueue("Use mine");
        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.TextOf(TruckPath).Should().Contain("\"Mine\"");
        _rig.Server.Requests.Any(r => r.Body != null && r.Body.Contains("\"force\":true")).Should().BeFalse();
    }

    [Fact]
    public async Task Conflict_cancel_changes_nothing()
    {
        var truck = await UploadedTruckAsync();
        await _rig.Manager.RenameCreationAsync(truck, "Mine");
        _rig.Server.ForeignCommit(TruckPath, "someone else\n");
        await CheckAsync();
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits);
        _rig.Server.TextOf(TruckPath).Should().Be("someone else\n");
        _rig.Manager.Creations.Should().ContainSingle();
    }

    [Fact]
    public async Task Deleting_a_linked_item_locally_asks_and_can_keep_the_repository_file()
    {
        var truck = await UploadedTruckAsync();

        _rig.Dialogs.Questions.Enqueue(false);
        await _rig.Manager.DeleteCreationAsync(truck);
        await Task.Delay(50);

        _rig.Server.ShaOf(TruckPath).Should().NotBeNull();
        _rig.Dialogs.QuestionTexts.Should().ContainSingle().Which.Should().Contain("deleted here");
        _rig.States.Get(GitStorageRig.Repo, "bc2c:" + truck.Id).Should().BeNull();
    }

    [Fact]
    public async Task Deleting_also_in_the_repository_is_one_commit_and_recoverable_from_history()
    {
        var truck = await UploadedTruckAsync();
        var commits = _rig.Server.Commits;

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Manager.DeleteCreationAsync(truck);
        await Task.Delay(100);

        _rig.Server.ShaOf(TruckPath).Should().BeNull();
        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.ShaOf("README.md").Should().NotBeNull();
    }

    [Fact]
    public async Task Browser_lists_only_item_files_and_offers_import_for_files_only_in_the_repository()
    {
        SeedForeign();
        var other = await new GitStorageRig().AddCreationAsync("Digger");
        _rig.Server.ForeignCommit("bc2/creations/Digger.bc2c.json", await _rig.Serializer.SerializeAsync(other));
        _rig.Server.ForeignCommit("bc2/notes.txt", "ignored\n");

        var listing = await _rig.Service.ListRepositoryAsync(default);

        listing.Creations.Should().ContainSingle();
        listing.Sequences.Should().BeEmpty();
        var entry = listing.Creations[0];
        entry.StateText.Should().Be("Only in repository");
        entry.Actions.Select(a => a.Id).Should().Equal("import", "delete");
        listing.Header.Should().Contain("o/r").And.Contain("main");
    }

    [Fact]
    public async Task Import_creates_the_item_links_it_and_reports_missing_sequences()
    {
        SeedForeign();
        var other = await new GitStorageRig().AddCreationAsync("Digger", "Wave");
        _rig.Server.ForeignCommit("bc2/creations/Digger.bc2c.json", await _rig.Serializer.SerializeAsync(other));
        var entry = (await _rig.Service.ListRepositoryAsync(default)).Creations.Single();

        await _rig.Service.RunEntryActionAsync(entry, entry.Actions.First(a => a.Id == "import"), default);

        var digger = _rig.Manager.Creations.Single();
        digger.Name.Should().Be("Digger");
        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Sequences missing: Wave");
        await CheckAsync();
        _rig.BadgeOf(digger).Should().Contain("Up to date");
    }

    [Fact]
    public async Task Import_never_overwrites_a_local_item_with_the_same_name()
    {
        SeedForeign();
        var local = await _rig.AddCreationAsync("Digger");
        var other = await new GitStorageRig().AddCreationAsync("Digger");
        _rig.Server.ForeignCommit("bc2/creations/Digger.bc2c.json", await _rig.Serializer.SerializeAsync(other));
        var listing = await _rig.Service.ListRepositoryAsync(default);
        listing.Creations.Single().Actions.Select(a => a.Id).Should().NotContain("import", "the same-named local item is matched, not duplicated");

        // a plain import of an unmatched file with a clashing name is renamed by the manager
        _rig.Server.ForeignCommit("bc2/creations/Digger2.bc2c.json", await _rig.Serializer.SerializeAsync(other));
        var second = (await _rig.Service.ListRepositoryAsync(default)).Creations.Single(e => e.Id.Contains("Digger2"));
        await _rig.Service.RunEntryActionAsync(second, second.Actions.First(a => a.Id == "import"), default);

        _rig.Manager.Creations.Select(c => c.Name).Should().BeEquivalentTo("Digger", "Digger 1");
        local.Name.Should().Be("Digger");
        _rig.Dialogs.Messages.Should().Contain(m => m.Contains("Digger 1"));
    }

    [Fact]
    public async Task Sequences_are_updated_in_place_and_keep_their_id()
    {
        SeedForeign();
        var wave = await _rig.AddSequenceAsync("Wave", (0.5f, 100), (1f, 200));
        await _rig.Service.RunPrimaryActionAsync(wave, default);
        _rig.Server.TextOf("bc2/sequences/Wave.bc2s.json").Should().Contain("\"ct\": \"bc2s\"");
        var id = wave.Id;
        _rig.Server.ForeignCommit("bc2/sequences/Wave.bc2s.json", _rig.Server.TextOf("bc2/sequences/Wave.bc2s.json")!.Replace("\"DurationMs\": 200", "\"DurationMs\": 999"));
        await CheckAsync();

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Service.RunPrimaryActionAsync(wave, default);

        wave.Id.Should().Be(id);
        _rig.Manager.Sequences.Should().ContainSingle();
        wave.ControlPoints.Select(p => p.DurationMs).Should().Equal(100, 999);
    }

    [Fact]
    public async Task Empty_repository_asks_before_creating_the_first_file()
    {
        var truck = await _rig.AddCreationAsync("Truck");

        _rig.Dialogs.Questions.Enqueue(false);
        await _rig.Service.RunPrimaryActionAsync(truck, default);
        _rig.Server.Head.Should().BeNull("declining must not write anything");

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Service.RunPrimaryActionAsync(truck, default);
        _rig.Server.Files.Keys.Should().BeEquivalentTo(new[] { RepoLayout.MarkerPath, TruckPath, TruckQrPath });
    }

    [Fact]
    public async Task File_deleted_in_the_repository_offers_three_ways_out()
    {
        var truck = await UploadedTruckAsync();
        _rig.Server.ForeignCommit(TruckPath, null);
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Deleted in repository");

        _rig.Dialogs.Picks.Enqueue("again");
        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.ShaOf(TruckPath).Should().NotBeNull();
        _rig.Dialogs.SelectionOptions.Should().HaveCount(3);
    }

    [Fact]
    public async Task Offline_shows_a_clear_message_and_changes_nothing()
    {
        SeedForeign();
        var truck = await _rig.AddCreationAsync("Truck");
        _rig.Server.Offline = true;
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Be("No connection. Nothing was changed.");
        _rig.Server.Commits.Should().Be(commits);
    }

    [Fact]
    public async Task A_read_only_token_gets_an_understandable_message()
    {
        SeedForeign();
        var truck = await _rig.AddCreationAsync("Truck");
        _rig.Server.FailWithStatus = 403;
        _rig.Server.FailMessage = "Resource not accessible by personal access token";

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Contents: read and write");
    }

    [Fact]
    public async Task Newer_marker_format_blocks_the_repository()
    {
        SeedForeign();
        _rig.Server.ForeignCommit(RepoLayout.MarkerPath, "{\"format\": 2}\n");
        var truck = await _rig.AddCreationAsync("Truck");
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("newer version");
        _rig.Server.Commits.Should().Be(commits);
    }

    [Fact]
    public async Task Missing_dialog_server_gives_a_message_instead_of_a_crash()
    {
        SeedForeign();
        var truck = await _rig.AddCreationAsync("Truck");
        _rig.Dialogs.DialogServerAvailable = false;

        var act = () => _rig.Service.RunPrimaryActionAsync(truck, default);

        await act.Should().NotThrowAsync();
        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("No dialog");
    }

    [Fact]
    public async Task Service_is_inactive_without_login_or_repository()
    {
        var noLogin = new GitStorageRig(signedIn: false);
        await noLogin.RefreshAsync();
        noLogin.Service.IsActive.Should().BeFalse();
        noLogin.BadgeOf(await noLogin.AddCreationAsync("Truck")).Should().BeEmpty();

        var noRepo = new GitStorageRig(configured: false);
        await noRepo.RefreshAsync();
        noRepo.Service.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Another_repository_has_its_own_state()
    {
        var truck = await UploadedTruckAsync();
        _rig.Settings.Repository = new BrickController2.GitStorage.GitHub.RepoRef("o", "other");
        await _rig.Service.ConfigurationChangedAsync();

        _rig.States.Get("o/other@main", "bc2c:" + truck.Id).Should().BeNull();
        _rig.States.Get(GitStorageRig.Repo, "bc2c:" + truck.Id).Should().NotBeNull();
    }
}
