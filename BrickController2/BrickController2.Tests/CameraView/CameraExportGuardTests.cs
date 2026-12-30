// Guard: the camera choice of a creation must never become part of the creation or of its export.
using System;
using System.Linq;
using System.Reflection;
using BrickController2.CameraView.Settings;
using BrickController2.CreationManagement;
using Newtonsoft.Json;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// The camera addresses and the choice of cameras are stored in the app preferences by creation id. These tests fail when
/// someone adds camera data to the creation model (database columns and share JSON) or writes it into the export.
/// </summary>
public class CameraExportGuardTests
{
    private static readonly Type[] ExportedTypes = [typeof(Creation), typeof(ControllerProfile), typeof(ControllerEvent), typeof(ControllerAction)];

    /// <summary>
    /// The JSON written by the creation export (same call as CreationManager.ExportCreationAsync) contains nothing of the cameras.
    /// </summary>
    [Fact]
    public void ExportedCreationJson_ContainsNoCameraData()
    {
        var prefs = new FakePreferences();
        var store = new CameraSettingsStore(prefs);
        var camera = CameraEntry.Create("Front camera", "http://secret-host.example:1984/api/stream.mjpeg?src=front");
        store.SaveCameras([camera]);
        var creation = new Creation { Id = 42, Name = "Truck" };
        creation.ControllerProfiles.Add(new ControllerProfile());
        store.SetSelection(creation.Id, [camera.Id]);

        var json = JsonConvert.SerializeObject(creation);

        Assert.DoesNotContain(camera.Id, json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-host", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Front camera", json, StringComparison.Ordinal);
        Assert.DoesNotContain("camera", json, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// No type of the creation model (stored in the database and exported) has a camera related member.
    /// </summary>
    [Fact]
    public void CreationModel_HasNoCameraMembers()
    {
        foreach (var type in ExportedTypes)
        {
            var members = type.GetMembers(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Select(m => m.Name);

            Assert.DoesNotContain(members, name => name.Contains("camera", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// The per-creation choice lives in the preferences section "Camera" only, under the creation id.
    /// </summary>
    [Fact]
    public void Selection_IsStoredInPreferencesOnly()
    {
        var prefs = new FakePreferences();
        var store = new CameraSettingsStore(prefs);
        store.SetSelection(7, ["x"]);

        Assert.All(prefs.Values.Keys, key => Assert.StartsWith("Camera/", key));
        Assert.Contains("Camera/Selection.7", prefs.Values.Keys);
    }
}
