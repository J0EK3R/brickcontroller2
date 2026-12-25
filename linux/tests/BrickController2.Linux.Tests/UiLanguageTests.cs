// Tests of the UI language: resolution rule, settings.json round trip and the request culture provider.
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Host;
using BrickController2.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// <see cref="UiLanguage.Resolve"/>: explicit choice, browser language, fallbacks.
/// </summary>
public class UiLanguageTests
{
    [Theory]
    [InlineData("en", "de", "en")]
    [InlineData("de", "en-US,en;q=0.9", "de")]
    [InlineData("de", null, "de")]
    [InlineData("en", null, "en")]
    public void ExplicitChoiceBeatsTheBrowser(string setting, string? header, string expected)
        => UiLanguage.Resolve(setting, header).Should().Be(expected);

    [Theory]
    [InlineData("de", "de")]
    [InlineData("de-DE", "de")]
    [InlineData("de-AT,de;q=0.9,en;q=0.8", "de")]
    [InlineData("en-US,en;q=0.9", "en")]
    [InlineData("fr", "en")]
    [InlineData("hu,hu-HU;q=0.9", "en")]
    [InlineData("fr,de;q=0.5", "de")]
    [InlineData("en;q=0.4,de;q=0.8", "de")]
    [InlineData("de;q=0", "en")]
    [InlineData("*", "en")]
    [InlineData(";;;,,q=", "en")]
    [InlineData("", "en")]
    [InlineData(null, "en")]
    public void SystemFollowsTheBrowserAndFallsBackToEnglish(string? header, string expected)
        => UiLanguage.Resolve("system", header).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("klingon")]
    [InlineData("DE ")]
    public void UnknownSettingsActLikeSystemOrTheirNormalForm(string? setting)
    {
        var expected = UiLanguage.Normalize(setting);
        UiLanguage.IsValid(expected).Should().BeTrue();
        UiLanguage.Resolve(setting, "de").Should().Be(expected == "system" ? "de" : expected);
    }

    [Fact]
    public void ServerCodeFollowsOnlyAnExplicitChoice()
    {
        UiLanguage.ForServer("system").Should().Be("en");
        UiLanguage.ForServer("de").Should().Be("de");
        UiLanguage.ForServer("nonsense").Should().Be("en");
    }

    [Fact]
    public void OnlyEnglishAndGermanAreOffered()
    {
        UiLanguage.Supported.Should().Equal("en", "de");
        UiLanguage.Choices.Should().Equal("system", "en", "de");
    }
}

/// <summary>
/// <c>Web:Language</c> in settings.json and the holder of the live value.
/// </summary>
public class UiLanguageSettingsTests
{
    [Fact]
    public void MissingKeyMeansSystem()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, "{\"web\":{\"url\":\"http://127.0.0.1:9000\"}}");

        HostSettings.Load(path, out var problem).Web.Language.Should().Be("system");
        problem.Should().BeNull();
    }

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    [InlineData("system")]
    public void ValueRoundTripsAndIsWrittenAsLanguageKey(string language)
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        var settings = new HostSettings();
        settings.Web.Language = language;

        settings.Save(path);

        File.ReadAllText(path).Should().Contain($"\"Language\": \"{language}\"");
        HostSettings.Load(path, out _).Web.Language.Should().Be(language);
    }

    [Fact]
    public void UnknownValueMeansSystemWithoutAProblem()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, "{\"web\":{\"language\":\"klingon\"}}");

        HostSettings.Load(path, out var problem).Web.Language.Should().Be("system");
        problem.Should().BeNull();
    }

    [Fact]
    public void HolderNormalizesAndChangesAtRunTime()
    {
        var holder = new UiLanguageSetting("bogus");
        holder.Value.Should().Be("system");

        holder.Set("de");

        holder.Value.Should().Be("de");
    }

    [Fact]
    public void GlobalizationIsNotInvariantSoGermanCanBeCreated()
        => System.Globalization.CultureInfo.GetCultureInfo("de").Name.Should().Be("de");
}

/// <summary>
/// The request culture provider of the host.
/// </summary>
public class UiRequestCultureTests
{
    private static async Task<string?> CultureOfAsync(string setting, string? acceptLanguage)
    {
        var options = UiRequestCulture.CreateOptions(new UiLanguageSetting(setting));
        var context = new DefaultHttpContext();
        if (acceptLanguage is not null)
        {
            context.Request.Headers.AcceptLanguage = acceptLanguage;
        }

        var result = await options.RequestCultureProviders.Single().DetermineProviderCultureResult(context);
        return result?.UICultures.Single().Value;
    }

    [Theory]
    [InlineData("system", "de-AT", "de")]
    [InlineData("system", "fr", "en")]
    [InlineData("system", null, "en")]
    [InlineData("en", "de", "en")]
    [InlineData("de", "en", "de")]
    public async Task ProviderAppliesTheResolutionRule(string setting, string? header, string expected)
        => (await CultureOfAsync(setting, header)).Should().Be(expected);

    [Fact]
    public void OnlyTheTwoCulturesAreSupported()
    {
        var options = UiRequestCulture.CreateOptions(new UiLanguageSetting());

        options.SupportedUICultures!.Select(c => c.Name).Should().Equal("en", "de");
        options.RequestCultureProviders.Should().HaveCount(1);
    }
}
