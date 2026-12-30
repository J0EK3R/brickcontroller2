// Flow tests of the QR image next to the item file: same commit, delete together, too large, missing image, no sync influence.
#pragma warning disable xUnit1051 // everything runs against in-memory fakes
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.GitStorage.GitHub;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BrickController2.Tests.GitStorage;

public class QrStorageTests
{
    private const string TruckPath = "bc2/creations/Truck.bc2c.json";
    private const string TruckQr = "bc2/creations/Truck.qr.png";
    private readonly GitStorageRig _rig = new();

    private async Task<Creation> UploadedTruckAsync()
    {
        _rig.Server.Seed(("README.md", "readme\n"));
        var truck = await _rig.AddCreationAsync("Truck");
        await _rig.Service.RunPrimaryActionAsync(truck, default);
        return truck;
    }

    private async Task CheckAsync()
    {
        await _rig.Service.ListRepositoryAsync(default);
        await _rig.RefreshAsync();
    }

    // a creation whose compact share text cannot fit into any QR code (random text does not compress)
    private async Task<Creation> HugeCreationAsync()
    {
        var bytes = new byte[6000];
        new Random(7).NextBytes(bytes);
        return await _rig.AddCreationAsync(Convert.ToBase64String(bytes));
    }

    [Fact]
    public async Task Upload_writes_json_and_png_in_one_commit_below_bc2()
    {
        _rig.Server.Seed(("README.md", "readme\n"));
        var truck = await _rig.AddCreationAsync("Truck");
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.BytesOf(TruckQr)!.Take(4).Should().Equal(0x89, 0x50, 0x4E, 0x47);
        _rig.Server.Files.Keys.Where(k => k.EndsWith(".png")).Should().OnlyContain(k => k.StartsWith("bc2/"));
        _rig.Dialogs.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task Png_is_sent_as_a_blob_first_and_the_tree_entry_uses_its_sha()
    {
        await UploadedTruckAsync();

        var requests = _rig.Server.Requests.Select(r => r.Method + " " + r.Path.Split("/repos/o/r").Last()).ToList();
        var blob = requests.LastIndexOf("POST /git/blobs");
        blob.Should().BeGreaterThan(-1);
        blob.Should().BeLessThan(requests.LastIndexOf("POST /git/trees"));
        var tree = JObject.Parse(_rig.Server.Requests.Last(r => r.Path.EndsWith("/git/trees")).Body!);
        var entry = tree["tree"]!.Single(e => (string)e["path"]! == TruckQr);
        entry["sha"]!.ToString().Should().Be(_rig.Server.ShaOf(TruckQr));
        entry["content"].Should().BeNull();
    }

    [Fact]
    public async Task Updating_the_item_rewrites_the_png_in_the_same_commit_and_keeps_the_path_after_a_rename()
    {
        var truck = await UploadedTruckAsync();
        var before = _rig.Server.ShaOf(TruckQr);
        await _rig.Manager.RenameCreationAsync(truck, "Big Truck");
        await CheckAsync();
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.ShaOf(TruckQr).Should().NotBe(before, "the name is part of the QR payload");
        _rig.Server.Files.Keys.Should().NotContain("bc2/creations/Big Truck.qr.png");
    }

    [Fact]
    public async Task Unchanged_item_creates_no_commit_and_no_png_entry()
    {
        var truck = await UploadedTruckAsync();
        var commits = _rig.Server.Commits;
        var blobs = _rig.Server.Requests.Count(r => r.Path.EndsWith("/git/blobs"));

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits);
        _rig.Server.Requests.Count(r => r.Path.EndsWith("/git/blobs")).Should().Be(blobs);
        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("up to date");
    }

    [Fact]
    public async Task Png_is_ignored_by_state_and_browser()
    {
        var truck = await UploadedTruckAsync();
        _rig.Server.ForeignCommit(TruckQr, "someone replaced the image\n");

        await CheckAsync();
        var listing = await _rig.Service.ListRepositoryAsync(default);

        _rig.BadgeOf(truck).Should().Contain("Up to date");
        listing.Creations.Should().ContainSingle();
        listing.Sequences.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_in_the_browser_removes_both_files_in_one_commit()
    {
        await UploadedTruckAsync();
        var entry = (await _rig.Service.ListRepositoryAsync(default)).Creations.Single();
        var commits = _rig.Server.Commits;

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Service.RunEntryActionAsync(entry, entry.Actions.First(a => a.Id == "delete"), default);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.ShaOf(TruckPath).Should().BeNull();
        _rig.Server.ShaOf(TruckQr).Should().BeNull();
        _rig.Server.ShaOf("README.md").Should().NotBeNull();
    }

    [Fact]
    public async Task Deleting_the_local_item_and_the_repository_file_removes_both_in_one_commit()
    {
        var truck = await UploadedTruckAsync();
        var commits = _rig.Server.Commits;

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Manager.DeleteCreationAsync(truck);
        await Task.Delay(100);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.ShaOf(TruckPath).Should().BeNull();
        _rig.Server.ShaOf(TruckQr).Should().BeNull();
    }

    [Fact]
    public async Task Delete_of_an_item_without_image_works()
    {
        _rig.Server.Seed(("README.md", "readme\n"));
        var other = await new GitStorageRig().AddCreationAsync("Truck");
        _rig.Server.ForeignCommit(TruckPath, await _rig.Serializer.SerializeAsync(other));
        var entry = (await _rig.Service.ListRepositoryAsync(default)).Creations.Single();

        _rig.Dialogs.Questions.Enqueue(true);
        await _rig.Service.RunEntryActionAsync(entry, entry.Actions.First(a => a.Id == "delete"), default);

        _rig.Server.ShaOf(TruckPath).Should().BeNull();
        _rig.Dialogs.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task Oversized_item_is_stored_without_image_and_the_user_is_told()
    {
        _rig.Server.Seed(("README.md", "readme\n"));
        var huge = await HugeCreationAsync();

        await _rig.Service.RunPrimaryActionAsync(huge, default);

        _rig.Server.Files.Keys.Count(k => k.StartsWith("bc2/creations/")).Should().Be(1);
        _rig.Server.Files.Keys.Should().NotContain(k => k.EndsWith(".png"));
        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("too large for a QR image");
    }

    [Fact]
    public async Task Growing_beyond_the_limit_removes_the_stale_image_in_the_same_commit()
    {
        var truck = await UploadedTruckAsync();
        _rig.Server.Files.Should().ContainKey(TruckQr);
        var bytes = new byte[6000];
        new Random(9).NextBytes(bytes);
        await _rig.Manager.RenameCreationAsync(truck, Convert.ToBase64String(bytes));
        await CheckAsync();
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.ShaOf(TruckQr).Should().BeNull();
        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("too large");
    }

    [Fact]
    public async Task Up_to_date_item_without_image_gets_the_image_alone()
    {
        var truck = await UploadedTruckAsync();
        _rig.Server.ForeignCommit(TruckQr, null);
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Up to date");
        var jsonSha = _rig.Server.ShaOf(TruckPath);
        var commits = _rig.Server.Commits;

        await _rig.Service.RunPrimaryActionAsync(truck, default);

        _rig.Server.Commits.Should().Be(commits + 1);
        _rig.Server.ShaOf(TruckQr).Should().NotBeNull();
        _rig.Server.ShaOf(TruckPath).Should().Be(jsonSha);
        JObject.Parse(_rig.Server.Requests.Last(r => r.Path.EndsWith("/git/commits")).Body!)["message"]!.ToString()
            .Should().Be("BC2: add QR image for creation \"Truck\"");
        _rig.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("QR image");
        await CheckAsync();
        _rig.BadgeOf(truck).Should().Contain("Up to date");
    }

    [Fact]
    public async Task Writes_stay_below_bc2_even_for_images()
    {
        await UploadedTruckAsync();

        var act = () => _rig.Client.CommitAsync(new RepoRef("o", "r"), "main", new[] { FileChange.OverwriteBytes("docs/x.png", new byte[] { 1 }) }, "x", default);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
