// Tests of the one-line summary of the camera settings group (real store on fake preferences, key-echo translation).
using System;
using Autofac;
using System.Collections.Generic;
using BrickController2.CameraView.Settings;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using Moq;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="CameraGroupSummary"/>.
/// </summary>
public class CameraGroupSummaryTests
{
    private readonly CameraSettingsStore _store = new(new FakePreferences());
    private readonly Mock<ITranslationService> _translation = new();

    public CameraGroupSummaryTests()
    {
        // the stub returns the key, with the German-style placeholder text for the count
        _translation.Setup(t => t.Translate(It.IsAny<string>())).Returns((string key) => key == "CameraSummaryCameras" ? "{0} cams" : key);
    }

    private CameraGroupSummary Summary() => new(_store, _translation.Object);

    private static CameraEntry Cam(string name) => CameraEntry.Create(name, "http://host:1984/api/stream.mjpeg?src=" + name);

    /// <summary>
    /// The summary belongs to the group of the camera rows.
    /// </summary>
    [Fact]
    public void GroupId_IsTheCameraGroup() => Assert.Equal("Camera", Summary().GroupId);

    /// <summary>
    /// A switched off panel is reported as off, whatever cameras exist.
    /// </summary>
    [Fact]
    public void Summary_IsOff_WhenThePanelIsOff()
    {
        _store.SaveCameras([Cam("a")]);
        _store.Enabled = false;

        Assert.Equal("CameraSummaryOff", Summary().Summary);
    }

    /// <summary>
    /// On shows the number of cameras with the matching wording.
    /// </summary>
    [Fact]
    public void Summary_IsOnWithTheCameraCount()
    {
        var summary = Summary();
        Assert.Equal("CameraSummaryOn \u00B7 CameraSummaryNoCameras", summary.Summary);

        _store.SaveCameras([Cam("a")]);
        Assert.Equal("CameraSummaryOn \u00B7 CameraSummaryOneCamera", summary.Summary);

        _store.SaveCameras([Cam("a"), Cam("b")]);
        Assert.Equal("CameraSummaryOn \u00B7 2 cams", summary.Summary);
    }

    /// <summary>
    /// Changes of the store are reported while attached, not after the detach.
    /// </summary>
    [Fact]
    public void Summary_RaisesPropertyChanged_WhenTheStoreChanges_UntilDetached()
    {
        var summary = Summary();
        var raised = new List<string?>();
        summary.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        summary.Attach();

        _store.Enabled = false;
        summary.Detach();
        _store.Enabled = true;

        Assert.Equal([nameof(ISettingsGroupSummary.Summary)], raised);
    }

    /// <summary>
    /// The module registers the summary next to the two rows.
    /// </summary>
    [Fact]
    public void Module_RegistersTheSummary()
    {
        var builder = new ContainerBuilder();
        builder.RegisterModule<BrickController2.CameraView.DI.CameraViewModule>();
        builder.RegisterInstance(new FakePreferences()).As<BrickController2.UI.Services.Preferences.IPreferencesService>();
        builder.RegisterInstance(_translation.Object).As<ITranslationService>();
        builder.RegisterInstance(Mock.Of<BrickController2.UI.Services.Background.IBackgroundService>()).As<BrickController2.UI.Services.Background.IBackgroundService>();
        using var container = builder.Build();

        var summaries = container.Resolve<IEnumerable<ISettingsGroupSummary>>();

        Assert.Single(summaries, s => s is CameraGroupSummary);
    }
}
