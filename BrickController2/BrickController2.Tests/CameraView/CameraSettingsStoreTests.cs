// Tests of the camera settings store: defaults, persistence, selections and tolerance of damaged values.
using System.Linq;
using BrickController2.CameraView.Settings;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="CameraSettingsStore"/>.
/// </summary>
public class CameraSettingsStoreTests
{
    private static CameraEntry Cam(string name) => CameraEntry.Create(name, "http://host:1984/api/stream.mjpeg?src=" + name);

    /// <summary>
    /// A fresh store: panel on, closed, 40 % size, no cameras.
    /// </summary>
    [Fact]
    public void Defaults_AreEnabledClosedAndEmpty()
    {
        var store = new CameraSettingsStore(new FakePreferences());

        Assert.True(store.Enabled);
        Assert.False(store.PanelOpen);
        Assert.Equal(0.4f, store.PanelSize);
        Assert.Empty(store.Cameras);
        Assert.Empty(store.GetSelection(null));
    }

    /// <summary>
    /// Values survive a new store instance on the same preferences, and the size is clamped.
    /// </summary>
    [Fact]
    public void Values_ArePersistedAndSizeIsClamped()
    {
        var prefs = new FakePreferences();
        var store = new CameraSettingsStore(prefs);
        store.Enabled = false;
        store.PanelOpen = true;
        store.PanelSize = 0.95f;
        var cameras = new[] { Cam("a"), Cam("b") };
        store.SaveCameras(cameras);

        var again = new CameraSettingsStore(prefs);

        Assert.False(again.Enabled);
        Assert.True(again.PanelOpen);
        Assert.Equal(0.7f, again.PanelSize);
        Assert.Equal(cameras, again.Cameras);
    }

    /// <summary>
    /// The Changed event fires for real changes only.
    /// </summary>
    [Fact]
    public void Changed_FiresOnlyForRealChanges()
    {
        var store = new CameraSettingsStore(new FakePreferences());
        var count = 0;
        store.Changed += (_, _) => count++;

        store.PanelOpen = false;
        store.PanelOpen = true;
        store.SaveCameras([Cam("a")]);

        Assert.Equal(2, count);
    }

    /// <summary>
    /// A creation uses its own choice, otherwise the global one; ids of deleted cameras disappear.
    /// </summary>
    [Fact]
    public void Selection_PerCreationWithGlobalFallback()
    {
        var store = new CameraSettingsStore(new FakePreferences());
        var a = Cam("a");
        var b = Cam("b");
        store.SaveCameras([a, b]);
        store.SetSelection(null, [a.Id]);
        store.SetSelection(7, [b.Id]);

        Assert.Equal([b.Id], store.GetSelection(7));
        Assert.Equal([a.Id], store.GetSelection(8));
        Assert.Equal([a.Id], store.GetSelection(null));

        store.SaveCameras([a]);

        Assert.Empty(store.GetSelection(7));
    }

    /// <summary>
    /// An own empty choice is kept (no camera for this creation) and does not fall back to the global one.
    /// </summary>
    [Fact]
    public void Selection_EmptyOwnChoiceIsKept()
    {
        var store = new CameraSettingsStore(new FakePreferences());
        var a = Cam("a");
        store.SaveCameras([a]);
        store.SetSelection(null, [a.Id]);
        store.SetSelection(3, []);

        Assert.Empty(store.GetSelection(3));
    }

    /// <summary>
    /// Selections of creations that no longer exist are forgotten, the others stay.
    /// </summary>
    [Fact]
    public void Prune_RemovesOrphanSelections()
    {
        var store = new CameraSettingsStore(new FakePreferences());
        var a = Cam("a");
        store.SaveCameras([a]);
        store.SetSelection(1, [a.Id]);
        store.SetSelection(2, [a.Id]);
        store.SetSelection(null, []);

        store.PruneSelections([2]);

        Assert.Equal([a.Id], store.GetSelection(2));
        Assert.Empty(store.GetSelection(1));
    }

    /// <summary>
    /// Damaged JSON in any value is read as empty instead of throwing.
    /// </summary>
    [Fact]
    public void DamagedJson_ReadsAsEmpty()
    {
        var prefs = new FakePreferences();
        prefs.Set(CameraSettingsStore.KeyCameras, "{not json", CameraSettingsStore.Section);
        prefs.Set(CameraSettingsStore.KeyGlobalSelection, "[1,", CameraSettingsStore.Section);
        prefs.Set(CameraSettingsStore.KeySelectionIndex, "x", CameraSettingsStore.Section);
        var store = new CameraSettingsStore(prefs);

        Assert.Empty(store.Cameras);
        Assert.Empty(store.GetSelection(null));
        store.PruneSelections([1]);
    }

    /// <summary>
    /// Entries with an unusable URL are not offered.
    /// </summary>
    [Fact]
    public void Entries_WithInvalidUrlAreIgnored()
    {
        var prefs = new FakePreferences();
        var store = new CameraSettingsStore(prefs);
        store.SaveCameras([new CameraEntry("1", "bad", "ftp://x/y"), Cam("good")]);

        var again = new CameraSettingsStore(prefs);

        Assert.Equal(["good"], again.Cameras.Select(c => c.Name));
    }

    /// <summary>
    /// URL validation accepts http and https only.
    /// </summary>
    [Theory]
    [InlineData("http://host:1984/x", true)]
    [InlineData(" https://host/x ", true)]
    [InlineData("rtsp://host/x", false)]
    [InlineData("host/x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidUrl_AcceptsHttpAndHttpsOnly(string? url, bool expected) => Assert.Equal(expected, CameraEntry.IsValidUrl(url));
}
