// Tests of the creation side of the web UI: action editor rules, sequence draft, import / export / copy, help rendering.
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.Web.Components;
using BrickController2.Web.Services;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The editing rules of a controller action (which fields apply, what is saved).
/// </summary>
[Collection("process-environment")]
public class ActionEditorModelTests
{
    private static ActionEditorModel NewModel(Harness h, InputDeviceEventType type, ControllerAction? existing = null)
        => new(h.Container.Resolve<IDeviceManager>(), h.Container.Resolve<ICreationManager>(), type, existing);

    [Fact]
    public async Task Axis_ShowsAxisFields_AndNoButtonFields()
    {
        using var h = await Harness.CreateAsync();
        await h.AddSBrickAsync();
        var model = NewModel(h, InputDeviceEventType.Axis);
        model.ShowAxisType.Should().BeTrue();
        model.ShowCharacteristic.Should().BeTrue();
        model.ShowZones.Should().BeTrue();
        model.ShowButtonType.Should().BeFalse();
        model.ShowMaxOutput.Should().BeTrue();
        model.Validate().Should().BeNull();
    }

    [Fact]
    public async Task Button_ShowsButtonTypes_WithoutMacroOnDevicesWithoutMacros()
    {
        using var h = await Harness.CreateAsync();
        await h.AddSBrickAsync();
        var model = NewModel(h, InputDeviceEventType.Button);
        model.ShowButtonType.Should().BeTrue();
        model.ShowZones.Should().BeFalse();
        model.ButtonTypes.Should().NotContain(ControllerButtonType.Macro).And.Contain(ControllerButtonType.Sequence);
        model.SupportsDeviceScope.Should().BeFalse();
    }

    [Fact]
    public async Task SequenceButton_NeedsAnExistingSequence()
    {
        using var h = await Harness.CreateAsync();
        await h.AddSBrickAsync();
        var creations = h.Container.Resolve<ICreationManager>();
        var model = NewModel(h, InputDeviceEventType.Button);
        model.SetButtonType(ControllerButtonType.Sequence);
        model.ShowSequence.Should().BeTrue();
        model.Validate().Should().Contain("sequence");
        await creations.AddSequenceAsync("Wave");
        model.Draft.SequenceName = "Wave";
        model.Validate().Should().BeNull();
    }

    [Fact]
    public async Task Validate_RejectsBadZonesAndMissingDevice()
    {
        using var h = await Harness.CreateAsync();
        NewModel(h, InputDeviceEventType.Axis).Validate().Should().Contain("device");
        await h.AddSBrickAsync();
        var model = NewModel(h, InputDeviceEventType.Axis);
        model.Draft.AxisDeadZonePercent = 60;
        model.Draft.AxisActiveZonePercent = 50;
        model.Validate().Should().Contain("dead zone");
    }

    [Fact]
    public async Task Save_NewAction_AndEditExisting_RoundTripEveryField()
    {
        using var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var (_, profile) = await h.AddAxisCreationAsync(device);
        var creations = h.Container.Resolve<ICreationManager>();
        var controllerEvent = profile.ControllerEvents.Single();
        var action = controllerEvent.ControllerActions.Single();

        var model = NewModel(h, InputDeviceEventType.Axis, action);
        model.SetChannel(2);
        model.Draft.IsInvert = true;
        model.Draft.AxisType = ControllerAxisType.Train;
        model.Draft.AxisCharacteristic = ControllerAxisCharacteristic.Exponential;
        model.Draft.MaxOutputPercent = 70;
        model.Draft.AxisActiveZonePercent = 90;
        model.Draft.AxisDeadZonePercent = 10;
        await model.SaveAsync(controllerEvent);

        var saved = creations.Creations.SelectMany(c => c.ControllerProfiles).SelectMany(p => p.ControllerEvents).SelectMany(e => e.ControllerActions).Single();
        saved.Channel.Should().Be(2);
        saved.IsInvert.Should().BeTrue();
        saved.AxisType.Should().Be(ControllerAxisType.Train);
        saved.AxisCharacteristic.Should().Be(ControllerAxisCharacteristic.Exponential);
        (saved.MaxOutputPercent, saved.AxisActiveZonePercent, saved.AxisDeadZonePercent).Should().Be((70, 90, 10));

        // a new action on another channel of the same input is added, not replaced
        var second = NewModel(h, InputDeviceEventType.Axis);
        second.SetChannel(1);
        await second.SaveAsync(controllerEvent);
        controllerEvent.ControllerActions.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(ControllerAxisCharacteristic.Linear, 0.5, 50)]
    [InlineData(ControllerAxisCharacteristic.Exponential, 0.5, 12.5)]
    [InlineData(ControllerAxisCharacteristic.Logarithmic, 0.125, 50)]
    public void Curve_MatchesPlayLogicMaths(ControllerAxisCharacteristic characteristic, double input, double expected)
    {
        var action = new ControllerAction { AxisCharacteristic = characteristic, AxisActiveZonePercent = 100 };
        ActionEditorModel.ApplyCurve(action, input).Should().BeApproximately(expected, 0.01);
    }

    [Fact]
    public async Task Curve_ScalesWithTheMaximumOutput()
    {
        using var h = await Harness.CreateAsync();
        await h.AddSBrickAsync();
        var model = NewModel(h, InputDeviceEventType.Axis);
        model.Draft.MaxOutputPercent = 60;
        model.Curve().Last().Output.Should().BeApproximately(60, 0.001);
        model.Curve().First().Output.Should().BeApproximately(-60, 0.001);
    }

    [Fact]
    public void Curve_DeadZoneInvertAndActiveZone()
    {
        var action = new ControllerAction { AxisDeadZonePercent = 20, AxisActiveZonePercent = 50, IsInvert = true };
        ActionEditorModel.ApplyCurve(action, 0.1).Should().Be(0);
        ActionEditorModel.ApplyCurve(action, 0.6).Should().BeApproximately(-100, 0.001);
        ActionEditorModel.ApplyCurve(action, -0.6).Should().BeApproximately(100, 0.001);
    }
}

/// <summary>
/// The sequence draft: validation and saving.
/// </summary>
[Collection("process-environment")]
public class SequenceDraftTests
{
    [Fact]
    public async Task Draft_ValidatesAndSaves()
    {
        using var h = await Harness.CreateAsync();
        var creations = h.Container.Resolve<ICreationManager>();
        var sequence = await creations.AddSequenceAsync("Wave");
        var draft = new SequenceDraft(sequence);
        draft.AddPoint();
        draft.AddPoint();
        draft.Points[0].Percent = 50;
        draft.Points[1].Percent = -25;
        draft.Points[1].DurationMs = 100;
        draft.Validate(false).Should().Contain("Step 2");
        draft.Points[1].DurationMs = 2000;
        draft.Validate(true).Should().Contain("exists");
        draft.Name = " ";
        draft.Validate(false).Should().Contain("empty");
        draft.Name = "Wave 2";
        draft.Loop = true;
        draft.Move(0, 1);
        draft.Validate(false).Should().BeNull();
        await draft.SaveAsync(creations);

        sequence.Name.Should().Be("Wave 2");
        sequence.Loop.Should().BeTrue();
        sequence.ControlPoints.Select(p => p.Value).Should().Equal(-0.25f, 0.5f);
        sequence.TotalDurationMs.Should().Be(3000);
    }
}

/// <summary>
/// Export, import and copy with the sharing format of the core.
/// </summary>
[Collection("process-environment")]
public class SharingServiceTests
{
    [Fact]
    public async Task Creation_ExportImportRoundTrip_KeepsProfilesAndActions()
    {
        using var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var (creation, _) = await h.AddAxisCreationAsync(device);
        var sharing = h.Container.Resolve<SharingService>();
        var json = await sharing.ExportAsync(creation);
        SharingService.Detect(json).Should().Be(ShareKind.Creation);

        var imported = await sharing.ImportCreationAsync(json);
        imported.Name.Should().Be("Car 1", "the name is taken, so a suffix is appended");
        var action = imported.ControllerProfiles.Single().ControllerEvents.Single().ControllerActions.Single();
        action.DeviceId.Should().Be(device.Id);
        action.MaxOutputPercent.Should().Be(100);
        h.Container.Resolve<ICreationManager>().Creations.Should().HaveCount(2);
    }

    [Fact]
    public async Task Sequence_RoundTrip_AndCopy()
    {
        using var h = await Harness.CreateAsync();
        var creations = h.Container.Resolve<ICreationManager>();
        var sharing = h.Container.Resolve<SharingService>();
        var sequence = await creations.AddSequenceAsync("Wave");
        await creations.UpdateSequenceAsync(sequence, "Wave", true, true, [new SequenceControlPoint { Value = 0.5f, DurationMs = 1000 }]);

        var imported = await sharing.ImportSequenceAsync(await sharing.ExportAsync(sequence));
        imported.Name.Should().Be("Wave 1");
        imported.Loop.Should().BeTrue();
        imported.ControlPoints.Single().Value.Should().Be(0.5f);

        var copy = await sharing.CopyAsync(sequence, "Mine");
        copy.Name.Should().Be("Mine");
        creations.Sequences.Should().HaveCount(3);
    }

    [Fact]
    public async Task Profile_ImportIntoAnotherCreation_AndCopy()
    {
        using var h = await Harness.CreateAsync();
        var device = await h.AddSBrickAsync();
        var (creation, profile) = await h.AddAxisCreationAsync(device);
        var creations = h.Container.Resolve<ICreationManager>();
        var sharing = h.Container.Resolve<SharingService>();
        var other = await creations.AddCreationAsync("Other");
        var imported = await sharing.ImportProfileAsync(other, await sharing.ExportAsync(profile));
        imported.Name.Should().Be("Drive");
        other.ControllerProfiles.Should().ContainSingle();

        await sharing.CopyAsync(creation, profile, "Drive copy");
        creation.ControllerProfiles.Select(p => p.Name).Should().BeEquivalentTo("Drive", "Drive copy");
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"ct\":\"bc2c\",\"p\":42}")]
    [InlineData("{\"ct\":\"bc2s\",\"p\":{\"Name\":\"x\"}}")]
    public async Task MalformedOrWrongKind_IsRejected(string json)
    {
        using var h = await Harness.CreateAsync();
        var sharing = h.Container.Resolve<SharingService>();
        var act = () => sharing.ImportCreationAsync(json);
        await act.Should().ThrowAsync<InvalidOperationException>();
        h.Container.Resolve<ICreationManager>().Creations.Should().BeEmpty();
    }

    [Fact]
    public void FileName_IsSafe()
    {
        SharingService.FileName("My car/2", ShareKind.Creation).Should().Be("My_car_2.bc2c.json");
        SharingService.FileName("///", ShareKind.Sequence).Should().Be("item.bc2s.json");
    }
}

/// <summary>
/// The help topics and their rendering.
/// </summary>
[Collection("process-environment")]
public class HelpPagesTests
{
    [Fact]
    public async Task Topics_AreListed_AndRenderedWithoutRawHtml()
    {
        using var h = await Harness.CreateAsync();
        var pages = h.Container.Resolve<HelpPages>();
        pages.Topics.Should().Contain(t => t.Path == "pages/creation-list");
        var rendered = await pages.RenderAsync("pages/creation-list", CultureInfo.GetCultureInfo("en"));
        rendered.Should().NotBeNull();
        rendered!.Value.Html.Should().Contain("<h1");
        rendered.Value.Html.Should().NotContain("<script");
        (await pages.RenderAsync("pages/does-not-exist", CultureInfo.GetCultureInfo("en"))).Should().BeNull();
    }

    [Fact]
    public async Task TopicFor_FollowsTheAppMapping_AndIsNullWithoutDocument()
    {
        using var h = await Harness.CreateAsync();
        var pages = h.Container.Resolve<HelpPages>();
        pages.TopicFor(DeviceType.SBrick).Should().Be("devices/sbrick");
        pages.TopicFor(DeviceType.MK4).Should().Be("devices/mk4");

        // every returned topic really exists as a document; types without one return null (no help button is drawn)
        foreach (var type in Enum.GetValues<DeviceType>())
        {
            var topic = pages.TopicFor(type);
            (topic is null).Should().Be(!pages.Topics.Any(t => t.Path == $"devices/{type.ToString().ToLowerInvariant()}"), $"{type}");
        }
    }
}

/// <summary>
/// The view modes of the list pages: stable keys, the order of the menu and tolerance against stale stored values.
/// </summary>
public class ListViewModeTests
{
    [Fact]
    public void All_HasTheEightExplorerViewsInMenuOrder()
    {
        ListViewInfo.All.Select(i => i.Mode).Should().Equal(
            ListViewMode.ExtraLarge, ListViewMode.Large, ListViewMode.Medium, ListViewMode.Small,
            ListViewMode.List, ListViewMode.Details, ListViewMode.Tiles, ListViewMode.Content);
        ListViewInfo.All.Select(i => i.Key).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void FromKey_RoundTrips_AndIgnoresUnknownValues()
    {
        foreach (var info in ListViewInfo.All)
        {
            ListViewInfo.FromKey(info.Key).Should().Be(info.Mode);
        }

        ListViewInfo.FromKey("nonsense").Should().BeNull();
        ListViewInfo.FromKey(null).Should().BeNull();
    }
}
