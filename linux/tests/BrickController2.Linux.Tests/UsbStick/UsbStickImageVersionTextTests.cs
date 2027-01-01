// Texts for the version of a firmware image (English and German): a release image shows its plain version, any other build
// text (git description, bare hash) is shown as the build and says that the image does not contain the version number.
using System;
using System.Globalization;
using BrickController2.Linux.UsbStick;
using BrickController2.Web.Resources;
using BrickController2.Web.Services;
using Autofac;
using FluentAssertions;
using Microsoft.Extensions.Localization;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

[Collection("process-environment")]
public sealed class UsbStickImageVersionTextTests
{
    private static void WithTexts(string culture, Action<IStringLocalizer<Strings>> check)
    {
        var previous = CultureInfo.CurrentUICulture;
        var harness = Harness.CreateAsync().GetAwaiter().GetResult();
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            check(harness.Container.Resolve<IStringLocalizer<Strings>>());
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            harness.Dispose();
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void ImageOfAReleaseShowsItsPlainVersion(string culture)
    {
        WithTexts(culture, L =>
        {
            UsbStickText.ImageVersion(L, StickImageOrigin.File, "v0.4.0").Should().Be("0.4.0");
            UsbStickText.ImageVersion(L, StickImageOrigin.File, "0.4.4").Should().Be("0.4.4");
        });
    }

    [Theory]
    [InlineData("en", "v0.1.0-21-g4342d39", "firmware build v0.1.0-21-g4342d39 (the image does not contain the version number)")]
    [InlineData("de", "v0.1.0-21-g4342d39", "Firmware-Stand v0.1.0-21-g4342d39 (die Datei enthält keine Versionsnummer)")]
    [InlineData("en", "8e1e742", "firmware build 8e1e742 (the image does not contain the version number)")] // the official release image: a bare hash
    [InlineData("de", "8e1e742", "Firmware-Stand 8e1e742 (die Datei enthält keine Versionsnummer)")]
    public void OtherBuildTextsAreShownAsTheBuildAndSayThatTheVersionNumberIsMissing(string culture, string text, string expected)
    {
        WithTexts(culture, L => UsbStickText.ImageVersion(L, StickImageOrigin.File, text).Should().Be(expected));
    }

    [Theory]
    [InlineData("en", "my.bin: BC2 stick image - 0.4.0")]
    [InlineData("de", "my.bin: BC2-Stick-Abbild - 0.4.0")]
    public void TheUploadLineSeparatesTheVersionFromTheName(string culture, string expected)
    {
        WithTexts(culture, L => L["{0}: BC2 stick image - {1}", "my.bin", "0.4.0"].Value.Should().Be(expected));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void VersionOfABundledImageAndOfAReleaseIsShownAsItIs(string culture)
    {
        WithTexts(culture, L =>
        {
            UsbStickText.ImageVersion(L, StickImageOrigin.Bundled, "0.4.4").Should().Be("0.4.4");
            UsbStickText.ImageVersion(L, StickImageOrigin.Release, "0.4.4").Should().Be("0.4.4");
            UsbStickText.ImageVersion(L, StickImageOrigin.Bundled, null).Should().BeEmpty();
            UsbStickText.ImageVersion(L, StickImageOrigin.File, null).Should().Be("?");
        });
    }

    [Fact]
    public void ImageThatIsNotAPlainVersionNeverChangesTheUpdateDecision()
    {
        // the shown text is not an input of the downgrade check: a build text without release version, so nothing is compared
        StickVersions.TryParse("v0.1.0-21-g4342d39").Should().BeNull();
        StickVersions.TryParse("v0.4.0").Should().Be(new Version(0, 4, 0));
    }
}
