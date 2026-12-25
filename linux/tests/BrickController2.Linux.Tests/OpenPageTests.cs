// Tests of the open page registry: the pages of the browser sessions report what they edit or play (task 200).
using System.Collections.Generic;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.CreationManagement;
using BrickController2.Linux.Platform;
using BrickController2.Web.Pages;
using BrickController2.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The registry itself: handles, kinds, circuit removal.
/// </summary>
public class OpenPageRegistryTests
{
    [Fact]
    public void ASetHandle_ShowsUpInTheSnapshot_AndDisposeRemovesIt()
    {
        var registry = new OpenPageRegistry();
        var handle = registry.Track("c1", OpenPageKind.CreationEditor);
        registry.Snapshot().EditedCreationIds.Should().BeEmpty("a handle without an id holds nothing");

        handle.Set(7);
        registry.Snapshot().EditedCreationIds.Should().BeEquivalentTo(new[] { 7 });
        registry.Snapshot().PlayedCreationIds.Should().BeEmpty();

        handle.Set(8);
        registry.Snapshot().EditedCreationIds.Should().BeEquivalentTo(new[] { 8 }, "Set replaces the id");

        handle.Dispose();
        registry.Snapshot().EditedCreationIds.Should().BeEmpty();
    }

    [Fact]
    public void TheKindsAreSeparated_AndTwoCircuitsAddUp()
    {
        var registry = new OpenPageRegistry();
        registry.Track("c1", OpenPageKind.Player).Set(1);
        registry.Track("c2", OpenPageKind.Player).Set(2);
        registry.Track("c2", OpenPageKind.SequenceEditor).Set(3);

        var snapshot = registry.Snapshot();
        snapshot.PlayedCreationIds.Should().BeEquivalentTo(new[] { 1, 2 });
        snapshot.EditedSequenceIds.Should().BeEquivalentTo(new[] { 3 });
        snapshot.EditedCreationIds.Should().BeEmpty();
    }

    [Fact]
    public void AClosedCircuit_DropsAllItsPages()
    {
        var registry = new OpenPageRegistry();
        registry.Track("c1", OpenPageKind.Player).Set(1);
        registry.Track("c1", OpenPageKind.CreationEditor).Set(2);
        registry.Track("c2", OpenPageKind.CreationEditor).Set(3);

        registry.RemoveCircuit("c1");

        var snapshot = registry.Snapshot();
        snapshot.PlayedCreationIds.Should().BeEmpty();
        snapshot.EditedCreationIds.Should().BeEquivalentTo(new[] { 3 });
    }

    [Fact]
    public void ZeroOrNullMeansNone()
    {
        var registry = new OpenPageRegistry();
        var handle = registry.Track("c1", OpenPageKind.Player);
        handle.Set(0);
        handle.Set(null);
        registry.Snapshot().PlayedCreationIds.Should().BeEmpty();
    }
}

/// <summary>
/// The pages report themselves while they are rendered and release the item when they go away.
/// </summary>
public class OpenPagePageTests
{
    // Renders one page, runs the check while it is alive, disposes the renderer and returns the snapshot afterwards.
    private static async Task<OpenPageSnapshot> WithPageAsync<T>(Harness h, IDictionary<string, object?> parameters, System.Action<OpenPageSnapshot> whileOpen)
        where T : IComponent
    {
        var registry = h.Container.Resolve<OpenPageRegistry>();
        var renderer = new HtmlRenderer(new AutofacServiceProvider(h.Container), NullLoggerFactory.Instance);
        await renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters)));
        whileOpen(registry.Snapshot());
        await renderer.DisposeAsync();
        return registry.Snapshot();
    }

    [Fact]
    public async Task TheCreationPage_ReportsTheCreation()
    {
        using var h = await Harness.CreateAsync();
        var creation = await h.Container.Resolve<ICreationManager>().AddCreationAsync("Car");

        var after = await WithPageAsync<CreationDetail>(h, new Dictionary<string, object?> { ["Id"] = creation.Id },
            open => open.EditedCreationIds.Should().BeEquivalentTo(new[] { creation.Id }));

        after.EditedCreationIds.Should().BeEmpty("leaving the page releases the creation");
    }

    [Fact]
    public async Task TheProfilePage_ReportsTheCreationOfTheProfile()
    {
        using var h = await Harness.CreateAsync();
        var creations = h.Container.Resolve<ICreationManager>();
        var creation = await creations.AddCreationAsync("Car");
        var profile = await creations.AddControllerProfileAsync(creation, "Drive");

        var after = await WithPageAsync<Profile>(h, new Dictionary<string, object?> { ["Id"] = profile.Id },
            open => open.EditedCreationIds.Should().BeEquivalentTo(new[] { creation.Id }));

        after.EditedCreationIds.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSequenceEditor_ReportsTheSequence()
    {
        using var h = await Harness.CreateAsync();
        var sequence = await h.Container.Resolve<ICreationManager>().AddSequenceAsync("Wave");

        var after = await WithPageAsync<SequenceEditor>(h, new Dictionary<string, object?> { ["Id"] = sequence.Id },
            open => open.EditedSequenceIds.Should().BeEquivalentTo(new[] { sequence.Id }));

        after.EditedSequenceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ThePlayerPage_ReportsTheCreationThatIsBeingPlayed()
    {
        using var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var (creation, profile) = await h.AddAxisCreationAsync(device);
        var session = h.Container.Resolve<PlaySession>();
        (await session.StartAsync("circuit-of-the-test", creation, profile)).Should().BeTrue();

        var after = await WithPageAsync<Play>(h, new Dictionary<string, object?>(),
            open => open.PlayedCreationIds.Should().BeEquivalentTo(new[] { creation.Id }));

        after.PlayedCreationIds.Should().BeEmpty("the page is gone");
        await session.StopAsync();
    }
}
