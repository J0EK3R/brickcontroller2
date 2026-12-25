// Tests of the language switch on the Appearance page and of rendering components in both UI cultures.
using System.Threading.Tasks;
using BrickController2.Web.Components;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The control posts to the language endpoint and shows the current choice; only the word "System" is translated.
/// </summary>
[Collection("process-environment")]
public class LanguageSwitchTests
{
    [Theory]
    [InlineData("en", "Language", "System (browser language)", "Apply")]
    [InlineData("de", "Sprache", "System (Browsersprache)", "Übernehmen")]
    public async Task LabelsFollowTheCultureButTheLanguageNamesStay(string culture, string label, string system, string apply)
    {
        using var harness = await Harness.CreateAsync();

        var html = await harness.RenderAsync<LanguageSwitch>(culture);

        html.Should().Contain("action=\"/settings/language\"").And.Contain("method=\"post\"");
        html.Should().Contain(label).And.Contain(system).And.Contain(apply);
        html.Should().Contain(">English<").And.Contain(">Deutsch<");
    }

    [Fact]
    public async Task TheCurrentChoiceIsPreselected()
    {
        using var harness = await Harness.CreateAsync();

        var html = await harness.RenderAsync<LanguageSwitch>("en");

        html.Should().Contain("<option value=\"system\" selected");
    }
}
