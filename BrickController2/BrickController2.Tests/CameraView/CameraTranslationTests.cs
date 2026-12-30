// Every text of the camera feature exists in all languages the app ships.
using System.Collections;
using System.Globalization;
using System.Resources;
using BrickController2.Helpers;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Checks the resource files for the keys used by the camera panel, settings rows and camera list page.
/// </summary>
public class CameraTranslationTests
{
    /// <summary>
    /// All translation keys of the camera feature (panel, settings rows, camera list page, go2rtc import).
    /// </summary>
    public static readonly string[] Keys =
    [
        "Camera", "CameraPanel", "Cameras", "CameraNoCameras", "CameraSelectHint", "CameraNoSignal", "CameraConnecting", "AddCamera", "EditCamera", "RenameCamera", "CameraEnabled",
        "DeleteCamera", "TestCamera", "CameraTest", "CameraName", "CameraUrl", "CameraDeleteQuestion", "CameraTestOk",
        "CameraTestFailed", "Go2RtcImport", "Go2RtcAddress", "Go2RtcPick", "Go2RtcAll", "Go2RtcNothingNew", "Go2RtcUnreachable",
        "Go2RtcHttpError", "Go2RtcBadResponse", "CameraSummaryOff", "CameraSummaryOn", "CameraSummaryNoCameras",
        "CameraSummaryOneCamera", "CameraSummaryCameras",
    ];

    /// <summary>
    /// Each key has its own non-empty entry in English, German and Hungarian (no silent fallback to the neutral file).
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("hu")]
    public void EveryKey_ExistsInEveryLanguage(string language)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        // en is the neutral resource file; de and hu are satellites read without parents.
        var set = ResourceHelper.TranslationResourceManager.GetResourceSet(language == "en" ? CultureInfo.InvariantCulture : culture, true, false);
        Assert.NotNull(set);

        foreach (var key in Keys)
        {
            var value = set.GetString(key);
            Assert.False(string.IsNullOrWhiteSpace(value), $"{key} missing for {language}");
        }
    }
}
