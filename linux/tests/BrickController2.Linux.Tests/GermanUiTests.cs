// Renders the main pages in German and English and checks that no English UI text is left in the German output.
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Web.Layout;
using BrickController2.Web.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Static renders of pages (see <see cref="Harness.RenderAsync{T}"/>) under the German and the English culture.
/// </summary>
[Collection("process-environment")]
public class GermanUiTests
{
    // English words of the UI that must not appear in a German render (names like "BrickController2" are fine)
    private static readonly string[] EnglishWords =
    [
        ">Devices<", ">Creations<", ">Sequences<", ">Settings<", ">Help<", ">More<", ">Scan for devices<", ">Add manually<",
        ">New creation<", ">New sequence<", ">Log out<", ">Back<", ">Cancel<", ">Delete<", ">Save<", "Search settings",
        "No topic matches", "Web access", "Appearance", ">Import<", ">Export<", ">Edit<", "No devices yet", "No creations yet",
    ];

    private static IDictionary<string, object?> Parameters(params (string Name, object? Value)[] values)
    {
        var parameters = new Dictionary<string, object?>();
        foreach (var (name, value) in values)
        {
            parameters[name] = value;
        }

        return parameters;
    }

    [Theory]
    [InlineData(typeof(Devices))]
    [InlineData(typeof(Creations))]
    [InlineData(typeof(Sequences))]
    [InlineData(typeof(More))]
    [InlineData(typeof(About))]
    [InlineData(typeof(Status))]
    [InlineData(typeof(Help))]
    [InlineData(typeof(ManualDevices))]
    [InlineData(typeof(ImportExport))]
    public async Task PagesHaveNoEnglishLabelsInGerman(System.Type page)
    {
        using var harness = await Harness.CreateAsync();

        var html = await RenderPageAsync(harness, page, "de");

        foreach (var word in EnglishWords)
        {
            html.Should().NotContain(word, $"{page.Name} must be translated");
        }
    }

    [Fact]
    public async Task DevicesPageIsGermanAndEnglish()
    {
        using var harness = await Harness.CreateAsync();

        var german = await harness.RenderAsync<Devices>("de");
        var english = await harness.RenderAsync<Devices>("en");

        german.Should().Contain("Geräte").And.Contain("Nach Geräten suchen").And.Contain("Noch keine Geräte");
        english.Should().Contain("Devices").And.Contain("Scan for devices").And.Contain("No devices yet");
    }

    [Theory]
    [InlineData("appearance", "Darstellung", "Sprache")]
    [InlineData("web-access", "Webzugriff", "Zugriffstoken")]
    [InlineData("host", "Host", "Datenordner")]
    public async Task EverySettingsTopicRendersInGerman(string topic, string title, string content)
    {
        using var harness = await Harness.CreateAsync();

        var german = await harness.RenderAsync<BrickController2.Web.Pages.Settings>("de", Parameters(("Topic", topic)));
        var english = await harness.RenderAsync<BrickController2.Web.Pages.Settings>("en", Parameters(("Topic", topic)));

        german.Should().Contain(title).And.Contain(content).And.Contain("Einstellungen durchsuchen");
        english.Should().Contain("Search settings").And.NotContain("Einstellungen durchsuchen");
    }

    [Fact]
    public void CoreTranslationsFollowTheCultureOfTheCurrentRequest()
    {
        var translation = new BrickController2.Linux.Platform.HostTranslationService(new BrickController2.Linux.Platform.HostLocalizationService());
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de");
            var german = translation.Translate("Devices");
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en");
            var english = translation.Translate("Devices");

            german.Should().Be("Geräte");
            english.Should().Be("Devices");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
    }

    [Fact]
    public async Task ConcurrentRendersKeepTheirOwnCulture()
    {
        using var harness = await Harness.CreateAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => harness.RenderAsync<More>(i % 2 == 0 ? "de" : "en")));

        results.Where((_, i) => i % 2 == 0).Should().OnlyContain(h => h.Contains("Mehr") && !h.Contains("Timed value series"));
        results.Where((_, i) => i % 2 == 1).Should().OnlyContain(h => h.Contains("Timed value series") && !h.Contains("Mehr"));
    }

    [Fact]
    public async Task MainLayoutNavigationIsTranslated()
    {
        using var harness = await Harness.CreateAsync();
        RenderFragment body = builder => builder.AddContent(0, "page body");
        var parameters = Parameters(("Body", body));

        var german = await harness.RenderAsync<MainLayout>("de", parameters);
        var english = await harness.RenderAsync<MainLayout>("en", parameters);

        german.Should().Contain("Geräte").And.Contain("Kreationen").And.Contain("Sequenzen").And.Contain("Hauptnavigation");
        english.Should().Contain("Devices").And.Contain("Creations").And.Contain("Main navigation");
    }

    [Fact]
    public async Task HelpIndexUsesTheCultureOfTheRender()
    {
        using var harness = await Harness.CreateAsync();

        var german = await harness.RenderAsync<Help>("de");
        var english = await harness.RenderAsync<Help>("en");

        german.Should().Contain("Hilfethemen").And.Contain("Wähle links ein Thema aus.");
        english.Should().Contain("Help topics").And.Contain("Choose a topic on the left.");
    }

    private static Task<string> RenderPageAsync(Harness harness, System.Type page, string language) => (Task<string>)typeof(Harness)
        .GetMethod(nameof(Harness.RenderAsync))!.MakeGenericMethod(page).Invoke(harness, [language, null])!;
}
