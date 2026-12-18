// Tests of the MCP module translator and its resource files (completeness, fallback, placeholders).
using System.Globalization;
using System.Linq;
using System.Resources;
using BrickController2.McpServer.Localization;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpTextsTests
{
    private static McpTexts For(string culture) => new(() => CultureInfo.GetCultureInfo(culture));

    [Theory]
    [InlineData("de", "MCP-Port")]
    [InlineData("hu", "MCP port")] // no Hungarian file: falls back to English
    [InlineData("", "MCP port")]
    public void Get_ReturnsTextOfTheCulture(string culture, string expected)
    {
        For(culture).Get("MCP port").Should().Be(expected);
    }

    [Fact]
    public void Get_UnknownKey_ReturnsTheKey()
    {
        For("de").Get("No such text").Should().Be("No such text");
    }

    [Fact]
    public void Format_FillsPlaceholders()
    {
        For("de").Format("Error: {0}", "boom").Should().Be("Fehler: boom");
    }

    [Fact]
    public void GermanFile_HasTheSameKeysAsTheNeutralFile_WithTheSamePlaceholders()
    {
        var manager = new ResourceManager(McpTexts.ResourceBaseName, typeof(McpTexts).Assembly);
        var neutral = manager.GetResourceSet(CultureInfo.InvariantCulture, true, true)!.Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
        var german = manager.GetResourceSet(CultureInfo.GetCultureInfo("de"), true, false)!.Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);

        german.Keys.Should().BeEquivalentTo(neutral.Keys);
        neutral.Values.Should().OnlyContain(v => v.Length > 0);
        german.Values.Should().OnlyContain(v => v.Length > 0);
        foreach (var (key, text) in neutral)
        {
            german[key].Contains("{0}").Should().Be(text.Contains("{0}"), key);
        }
    }
}
