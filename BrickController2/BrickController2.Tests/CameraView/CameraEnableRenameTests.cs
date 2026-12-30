// Tests of the camera enable flag and the rename button: persistence, panel selection, summary, view model and go2rtc import.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Settings;
using BrickController2.CameraView.UI;
using BrickController2.CreationManagement;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;
using BrickController2.UI.ViewModels;
using Moq;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="CameraEntry.Enabled"/>, <see cref="CameraPanelSelection"/>, the summary count, the view model
/// commands ToggleEnabled / Rename / Edit and <see cref="Go2RtcImporter.NewStreamNames"/>.
/// </summary>
public class CameraEnableRenameTests
{
    private static readonly Uri Base = new("http://host:1984");

    private readonly FakePreferences _prefs = new();
    private readonly CameraSettingsStore _store;
    private readonly Mock<IDialogService> _dialogs = new();

    public CameraEnableRenameTests()
    {
        _store = new CameraSettingsStore(_prefs);
    }

    private static CameraEntry Cam(string name, bool enabled = true) =>
        CameraEntry.Create(name, Go2RtcImporter.BuildStreamUrl(Base, name)) with { Enabled = enabled };

    private CameraSettingsPageViewModel ViewModel()
    {
        var translation = new Mock<ITranslationService>();
        translation.Setup(t => t.Translate(It.IsAny<string>())).Returns((string key) => key);
        return new CameraSettingsPageViewModel(
            Mock.Of<INavigationService>(), translation.Object, _store, _dialogs.Object, new Go2RtcImporter(), new CameraConnectionTester(),
            Mock.Of<ICreationManager>());
    }

    private void InputReturns(bool ok, string text) =>
        _dialogs.Setup(d => d.ShowInputDialogAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<KeyboardType>(),
                It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InputDialogResult(ok, text));

    /// <summary>
    /// Stored JSON of the time before the flag existed reads as enabled.
    /// </summary>
    [Fact]
    public void OldJsonWithoutEnabled_ReadsAsEnabled()
    {
        _prefs.Set(CameraSettingsStore.KeyCameras, "[{\"Id\":\"a\",\"Name\":\"A\",\"Url\":\"http://h:1/x\"}]", CameraSettingsStore.Section);

        var store = new CameraSettingsStore(_prefs);

        Assert.True(Assert.Single(store.Cameras).Enabled);
    }

    /// <summary>
    /// The disabled state survives a new store instance; EnabledCameras hides it while Cameras keeps it.
    /// </summary>
    [Fact]
    public void Disabled_IsPersisted_AndOnlyHiddenFromEnabledCameras()
    {
        var a = Cam("a");
        var b = Cam("b", enabled: false);
        _store.SaveCameras([a, b]);

        var again = new CameraSettingsStore(_prefs);

        Assert.Equal([a, b], again.Cameras);
        Assert.Equal([a], again.EnabledCameras);
    }

    /// <summary>
    /// The selection keeps the id of a disabled camera; the panel ignores it, and enabling brings it back.
    /// </summary>
    [Fact]
    public void Selection_KeepsDisabledIds_AndReEnablingRestoresThem()
    {
        var a = Cam("a");
        var b = Cam("b");
        _store.SaveCameras([a, b]);
        _store.SetSelection(7, [a.Id, b.Id]);

        _store.SaveCameras([a, b with { Enabled = false }]);
        Assert.Equal([a.Id, b.Id], _store.GetSelection(7));
        Assert.Equal([a.Id], CameraPanelSelection.Resolve(_store.EnabledCameras, _store.GetSelection(7)).Chosen);

        _store.SaveCameras([a, b]);
        Assert.Equal([a.Id, b.Id], CameraPanelSelection.Resolve(_store.EnabledCameras, _store.GetSelection(7)).Chosen);
    }

    /// <summary>
    /// Unknown ids and an all-disabled list give an empty result without an exception.
    /// </summary>
    [Fact]
    public void Resolve_IgnoresUnknownIds_AndHandlesNoEnabledCamera()
    {
        var a = Cam("a");

        Assert.Equal([a], CameraPanelSelection.Resolve([a], ["ghost", a.Id, a.Id]).Wanted);
        var none = CameraPanelSelection.Resolve([], [a.Id]);
        Assert.Empty(none.Chosen);
        Assert.Empty(none.Wanted);
    }

    /// <summary>
    /// The summary counts enabled cameras only.
    /// </summary>
    [Fact]
    public void Summary_CountsEnabledCamerasOnly()
    {
        var translation = new Mock<ITranslationService>();
        translation.Setup(t => t.Translate(It.IsAny<string>())).Returns((string key) => key);
        var summary = new CameraGroupSummary(_store, translation.Object);

        _store.SaveCameras([Cam("a"), Cam("b", false)]);
        Assert.EndsWith("CameraSummaryOneCamera", summary.Summary);

        _store.SaveCameras([Cam("a", false)]);
        Assert.EndsWith("CameraSummaryNoCameras", summary.Summary);
    }

    /// <summary>
    /// The toggle command flips the flag and keeps id, name and address.
    /// </summary>
    [Fact]
    public void ToggleEnabled_FlipsOnlyTheFlag()
    {
        var a = Cam("a");
        _store.SaveCameras([a]);
        var vm = ViewModel();

        vm.ToggleEnabledCommand.Execute(vm.Cameras[0]);

        var saved = Assert.Single(_store.Cameras);
        Assert.Equal(a with { Enabled = false }, saved);
        Assert.False(vm.Cameras[0].Enabled);
    }

    /// <summary>
    /// Rename changes only the (trimmed) name; id, address, flag and selection stay.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rename_KeepsIdUrlEnabledAndSelection(bool enabled)
    {
        var a = Cam("a", enabled);
        _store.SaveCameras([a]);
        _store.SetSelection(3, [a.Id]);
        InputReturns(true, "  Front  ");
        var vm = ViewModel();

        vm.RenameCommand.Execute(vm.Cameras[0]);

        Assert.Equal(a with { Name = "Front" }, Assert.Single(_store.Cameras));
        Assert.Equal([a.Id], _store.GetSelection(3));
    }

    /// <summary>
    /// A cancelled dialog changes nothing.
    /// </summary>
    [Fact]
    public void Rename_Cancelled_ChangesNothing()
    {
        var a = Cam("a");
        _store.SaveCameras([a]);
        InputReturns(false, "x");
        var vm = ViewModel();

        vm.RenameCommand.Execute(vm.Cameras[0]);

        Assert.Equal([a], _store.Cameras);
    }

    /// <summary>
    /// The rename dialog rejects an empty name.
    /// </summary>
    [Fact]
    public void Rename_DialogValidation_RejectsEmptyName()
    {
        _store.SaveCameras([Cam("a")]);
        Predicate<string>? predicate = null;
        _dialogs.Setup(d => d.ShowInputDialogAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<KeyboardType>(),
                It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, KeyboardType _, Predicate<string> p, CancellationToken _) => predicate = p)
            .ReturnsAsync(new InputDialogResult(false, string.Empty));
        var vm = ViewModel();

        vm.RenameCommand.Execute(vm.Cameras[0]);

        Assert.NotNull(predicate);
        Assert.False(predicate!(" "));
        Assert.True(predicate!("Front"));
    }

    /// <summary>
    /// A renamed or disabled camera is still known to the go2rtc import (matching by address), so nothing is offered again.
    /// </summary>
    [Fact]
    public void Import_DoesNotOfferRenamedOrDisabledCameras()
    {
        var renamed = Cam("a") with { Name = "My name" };
        var disabled = Cam("b", false);

        var open = Go2RtcImporter.NewStreamNames(Base, ["a", "b", "c"], [renamed, disabled]);

        Assert.Equal(["c"], open);
    }
}
