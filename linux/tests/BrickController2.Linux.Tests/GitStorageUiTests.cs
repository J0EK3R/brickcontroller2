// Tests of the web UI side of the external store (git storage): state badges, the Repository action, the repository
// browser page and the clickable addresses in dialogs. The real sync service lives in the git storage block; these tests use
// a fake of the core seam IItemSyncService, so they run without any network.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;
using BrickController2.CreationManagement.Sync;
using BrickController2.Web.Components;
using BrickController2.Web.Pages;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// A scripted <see cref="IItemSyncService"/>: active or not, one badge text per item name, and a record of what was asked.
/// </summary>
public sealed class FakeSyncService : IItemSyncService
{
    /// <summary>
    /// Whether the fake behaves like a connected repository.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <inheritdoc />
    public int Version => 0;

    /// <inheritdoc />
    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public string ActionTitle => "Repository";

    /// <inheritdoc />
    public string RefreshTitle => "Refresh";

    /// <inheritdoc />
    public string EmptyText => "Nothing stored yet.";

    /// <summary>
    /// Badge text per item name.
    /// </summary>
    public Dictionary<string, string> Badges { get; } = new();

    /// <summary>
    /// Names of the items the Repository action ran for.
    /// </summary>
    public List<string> Primary { get; } = new();

    /// <summary>
    /// What the repository browser shows.
    /// </summary>
    public RepositoryListing Listing { get; set; } = new("owner/repo - main - checked 12:00", [], []);

    /// <summary>
    /// How many times the local side was refreshed.
    /// </summary>
    public int Refreshes { get; private set; }

    /// <inheritdoc />
    public string GetBadge(IShareable item) => IsActive && Badges.TryGetValue(item.Name, out var text) ? text : string.Empty;

    /// <inheritdoc />
    public Task RefreshAsync(CancellationToken token)
    {
        Refreshes++;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RunPrimaryActionAsync(IShareable item, CancellationToken token)
    {
        Primary.Add(item.Name);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<RepositoryListing> ListRepositoryAsync(CancellationToken token) => Task.FromResult(Listing);

    /// <inheritdoc />
    public Task RunEntryActionAsync(RepositoryEntry entry, RepositoryEntryAction action, CancellationToken token) => Task.CompletedTask;
}

/// <summary>
/// The pages with an active and with an inactive sync service.
/// </summary>
[Collection("process-environment")]
public class GitStorageUiTests
{
    private static async Task<(Harness Harness, FakeSyncService Sync)> CreateAsync(bool active = true)
    {
        var sync = new FakeSyncService { IsActive = active };
        var harness = await Harness.CreateAsync(b => b.RegisterInstance(sync).As<IItemSyncService>());
        return (harness, sync);
    }

    [Fact]
    public async Task Creations_ShowTheBadgeAndTheRepositoryButton_WhenARepositoryIsConnected()
    {
        var (h, sync) = await CreateAsync();
        using var _ = h;
        await h.Container.Resolve<ICreationManager>().AddCreationAsync("Truck");
        sync.Badges["Truck"] = "\u2191 Changed locally";

        var html = await h.RenderAsync<Creations>("en");

        html.Should().Contain("data-sync-badge=\"Truck\"").And.Contain("Changed locally").And.Contain("class=\"badge sync-badge info\"");
        html.Should().Contain("data-sync-action=\"Truck\"");
        sync.Refreshes.Should().BeGreaterThan(0, "the page asks for the local side of the marks when it opens");
    }

    [Fact]
    public async Task Creations_ShowNothingExtra_WhileNoRepositoryIsConnected()
    {
        var (h, sync) = await CreateAsync(active: false);
        using var _ = h;
        await h.Container.Resolve<ICreationManager>().AddCreationAsync("Truck");
        sync.Badges["Truck"] = "\u2191 Changed locally";

        var html = await h.RenderAsync<Creations>("en");

        html.Should().Contain("Truck").And.NotContain("data-sync-badge").And.NotContain("data-sync-action");
    }

    [Fact]
    public async Task Sequences_ShowTheBadgeWithItsColour_AndTheRepositoryButton()
    {
        var (h, sync) = await CreateAsync();
        using var _ = h;
        await h.Container.Resolve<ICreationManager>().AddSequenceAsync("Wave");
        sync.Badges["Wave"] = "\u26A0 Conflict";

        var html = await h.RenderAsync<Sequences>("en");

        html.Should().Contain("class=\"badge sync-badge warn\"").And.Contain("Conflict").And.Contain("data-sync-action=\"Wave\"");
    }

    [Theory]
    [InlineData("\u2713 Up to date", "ok")]
    [InlineData("\u2193 Changed in repository", "info")]
    [InlineData("\u25CB Not in repository", "")]
    public async Task TheBadgeColourFollowsTheMarkOfTheState(string text, string css)
    {
        var (h, sync) = await CreateAsync();
        using var _ = h;
        await h.Container.Resolve<ICreationManager>().AddSequenceAsync("S");
        sync.Badges["S"] = text;

        var html = await h.RenderAsync<Sequences>("en");

        html.Should().Contain($"class=\"badge sync-badge {css}\"");
    }

    [Fact]
    public async Task TheRepositoryBrowser_ListsCreationsAndSequences_WithTheirState()
    {
        using var h = await Harness.CreateAsync();
        var action = new RepositoryEntryAction("import", "Import");
        var listing = new RepositoryListing(
            "owner/repo - main - checked 12:00",
            [new RepositoryEntry("bc2/creations/truck.bc2c.json", "Truck", "Only in repository", [action])],
            [new RepositoryEntry("bc2/sequences/wave.bc2s.json", "Wave", "Up to date", [])]);

        var html = await h.RenderAsync<RepositoryListingView>("en", new Dictionary<string, object?> { ["Listing"] = listing });

        html.Should().Contain("owner/repo - main - checked 12:00");
        html.Should().Contain("data-entry=\"bc2/creations/truck.bc2c.json\"").And.Contain("Truck").And.Contain("Only in repository");
        html.Should().Contain("data-entry=\"bc2/sequences/wave.bc2s.json\"").And.Contain("Wave");
        html.Should().Contain("id=\"repository-creations\"").And.Contain("id=\"repository-sequences\"");
        html.Should().MatchRegex("data-entry=\"bc2/sequences/wave.bc2s.json\"[^>]*disabled", "a row without actions cannot be opened");
    }

    [Fact]
    public async Task TheRepositoryBrowser_ShowsTheEmptyText_WhenNothingIsStored()
    {
        using var h = await Harness.CreateAsync();
        var empty = new RepositoryListing("owner/repo - main - checked 12:00", [], []);

        var html = await h.RenderAsync<RepositoryListingView>("en", new Dictionary<string, object?>
        {
            ["Listing"] = empty,
            ["Title"] = "Repository",
            ["EmptyText"] = "Nothing stored yet.",
        });

        html.Should().Contain("Nothing stored yet.").And.NotContain("id=\"repository-creations\"");
    }

    [Fact]
    public async Task TheRepositoryPage_StartsWithTheLoadingText()
    {
        var (h, _) = await CreateAsync();
        using var _ = h;

        // the first read starts after the first render (see the page), so a static render shows the waiting state
        var html = await h.RenderAsync<Repository>("en");

        html.Should().Contain("id=\"repository-loading\"").And.Contain("id=\"repository-refresh\"");
    }

    [Fact]
    public async Task More_OffersTheRepositoryPage_OnlyWhileConnected()
    {
        var (connected, _) = await CreateAsync();
        using (connected)
        {
            (await connected.RenderAsync<More>("en")).Should().Contain("href=\"repository\"");
        }

        var (idle, _) = await CreateAsync(active: false);
        using (idle)
        {
            (await idle.RenderAsync<More>("en")).Should().NotContain("href=\"repository\"");
        }
    }

    [Fact]
    public async Task WithoutAnyModule_TheInactiveDefaultIsRegistered()
    {
        using var h = await Harness.CreateAsync();

        h.Container.Resolve<IItemSyncService>().IsActive.Should().BeFalse();
        (await h.RenderAsync<Creations>("en")).Should().NotContain("data-sync-badge");
    }

    [Fact]
    public void LinkedText_MakesWebAddressesClickable_WithoutTheClosingPunctuation()
    {
        var parts = LinkedText.Split("Your code: ABCD-1234\nEnter it on https://github.com/login/device.");

        parts.Select(p => (p.Text, p.IsLink)).Should().Equal(
            ("Your code: ABCD-1234\nEnter it on ", false),
            ("https://github.com/login/device", true),
            (".", false));
    }

    [Theory]
    [InlineData("see https://phish.example/login now")]
    [InlineData("see https://github.com.example.org/login now")]
    [InlineData("see https://github.com@example.org/login now")]
    [InlineData("see https://example.org/github.com now")]
    [InlineData("see http://github.com/login/device now")]
    public void LinkedText_LinksOnlyHttpsGitHub_EverythingElseStaysText(string text)
    {
        // foreign hosts, look-alike hosts (also through user info) and plain http are never clickable
        var parts = LinkedText.Split(text);

        parts.Should().ContainSingle().Which.IsLink.Should().BeFalse();
        parts[0].Text.Should().Be(text);
    }

    [Fact]
    public void LinkedText_TrimsClosingQuotes_AndAcceptsWwwHost()
    {
        var parts = LinkedText.Split("Open 'https://www.github.com/login/device' now");

        parts.Where(p => p.IsLink).Should().ContainSingle().Which.Text.Should().Be("https://www.github.com/login/device");
        string.Concat(parts.Select(p => p.Text)).Should().Be("Open 'https://www.github.com/login/device' now");
    }

    [Fact]
    public void LinkedText_KeepsAForeignAddressInsideTheSurroundingText()
    {
        var parts = LinkedText.Split("a https://x.example b https://github.com/y c");

        parts.Select(p => p.Text).Should().Equal("a https://x.example b ", "https://github.com/y", " c");
    }

    [Fact]
    public void LinkedText_LeavesOtherSchemesAlone()
    {
        LinkedText.Split("javascript:alert(1) and ftp://x").Should().ContainSingle().Which.IsLink.Should().BeFalse();
    }

    [Fact]
    public async Task LinkedText_RendersAnchorsThatOpenInANewTab()
    {
        using var h = await Harness.CreateAsync();

        var html = await h.RenderAsync<LinkedText>("en", new Dictionary<string, object?> { ["Text"] = "Go to https://github.com/login/device now" });

        html.Should().Contain("<a href=\"https://github.com/login/device\" target=\"_blank\" rel=\"noopener noreferrer\">https://github.com/login/device</a>");
        html.Should().Contain("Go to ").And.Contain(" now");
    }
}
