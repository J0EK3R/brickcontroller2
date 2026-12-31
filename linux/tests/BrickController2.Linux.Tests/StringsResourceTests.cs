// Completeness tests of the UI resources: English and German match, every text used in the source exists, nothing is
// duplicated from the core translations and nothing is left unused.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Resources;
using System.Text.RegularExpressions;
using BrickController2.Helpers;
using BrickController2.Web.Components;
using BrickController2.Web.Resources;
using BrickController2.Web.Services;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Strings.resx (English) and Strings.de.resx (German) against each other and against the source code.
/// </summary>
public partial class StringsResourceTests
{
    // German texts that are legitimately the same as the English ones (names, loan words, units)
    private static readonly HashSet<string> SameInBothLanguages =
    [
        "Details", "Host", "Status", "Name", "Filter", "Firmware", "Servo", "Start", "Pause", "Adapter", "Advertiser",
        "Gamepad: {0}", "Simulation", "settings.json", "deutsch", "advertising", "Status:", "Open", "Details", "Commit", "Commit {0}", "Stick",
    ];

    private static readonly ResourceManager Manager = new("BrickController2.Web.Resources.Strings", typeof(Strings).Assembly);

    /// <summary>
    /// All entries of one culture without the parent chain (null = neutral English).
    /// </summary>
    private static Dictionary<string, string> Entries(string? culture)
    {
        var set = Manager.GetResourceSet(culture is null ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(culture), createIfNotExists: true, tryParents: false);
        set.Should().NotBeNull($"the resource set of '{culture ?? "neutral"}' must exist");
        return set!.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    /// <summary>
    /// The web source folder (found from the test output folder).
    /// </summary>
    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src");
            if (Directory.Exists(Path.Combine(candidate, "BrickController2.Web")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("The source folder was not found above " + AppContext.BaseDirectory);
    }

    private static IEnumerable<string> SourceFiles() =>
        new[] { "BrickController2.Web", "BrickController2.Host" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(SourceRoot(), project), "*.*", SearchOption.AllDirectories))
            .Where(f => (f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}Resources{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    [GeneratedRegex(@"(?:\bL\[|UiText\.Key\()\s*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex OwnKeyPattern();

    [GeneratedRegex(@"\bC\[\s*""((?:[^""\\]|\\.)*)""\s*\]")]
    private static partial Regex CoreKeyPattern();

    private static string Unescape(string literal) => Regex.Unescape(literal);

    private static HashSet<string> LiteralsIn(Regex pattern) =>
        SourceFiles().SelectMany(f => pattern.Matches(File.ReadAllText(f)).Select(m => Unescape(m.Groups[1].Value))).ToHashSet();

    /// <summary>
    /// Texts that the code looks up through data (list views, fixed settings topics, the reasons of a refused connect) instead of a literal.
    /// </summary>
    private static IEnumerable<string> DataDrivenKeys(HashSet<string> coreEnglish)
        => ListViewInfo.All.Select(i => i.Label).Concat(SettingsTopics.SourceTexts).Concat(BrickController2.Linux.UsbStick.StickConnectAttempt.AllTexts).Where(t => !coreEnglish.Contains(t));

    private static Dictionary<string, string> CoreEntries(string? culture)
    {
        var set = ResourceHelper.TranslationResourceManager.GetResourceSet(
            culture is null ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(culture), createIfNotExists: true, tryParents: false);
        return set!.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    [Fact]
    public void EveryEnglishTextHasAGermanOneAndTheOtherWayRound()
    {
        var english = Entries(null);
        var german = Entries("de");

        german.Keys.Except(english.Keys).Should().BeEmpty("German entries need an English key");
        english.Keys.Except(german.Keys).Should().BeEmpty("English entries need a German translation");
        english.Should().NotBeEmpty();
    }

    [Fact]
    public void NoValueIsEmptyAndPlaceholdersAgree()
    {
        var english = Entries(null);
        var german = Entries("de");

        foreach (var (key, value) in english)
        {
            value.Trim().Should().NotBeEmpty(key);
            german[key].Trim().Should().NotBeEmpty(key);
            Placeholders(german[key]).Should().Equal(Placeholders(key), $"German placeholders of '{key}'");
            Placeholders(value).Should().Equal(Placeholders(key), $"English placeholders of '{key}'");
        }
    }

    private static List<string> Placeholders(string text) =>
        Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();

    [Fact]
    public void GermanDiffersFromEnglishExceptForTheAllowList()
    {
        var english = Entries(null);
        var german = Entries("de");

        var same = english.Where(e => e.Value == german[e.Key]).Select(e => e.Key).Except(SameInBothLanguages).ToList();

        same.Should().BeEmpty("these texts are untranslated; translate them or add them to the allow list");
    }

    [Fact]
    public void EveryTextUsedInTheSourceExistsInBothFiles()
    {
        var english = Entries(null);
        var german = Entries("de");
        var core = CoreEntries(null).Values.ToHashSet();

        var used = LiteralsIn(OwnKeyPattern()).Concat(DataDrivenKeys(core)).ToHashSet();

        used.Except(english.Keys).Should().BeEmpty("missing in Strings.resx");
        used.Except(german.Keys).Should().BeEmpty("missing in Strings.de.resx");
    }

    [Fact]
    public void NoTextIsUnused()
    {
        var english = Entries(null);
        var core = CoreEntries(null).Values.ToHashSet();
        var used = LiteralsIn(OwnKeyPattern()).Concat(DataDrivenKeys(core)).ToHashSet();

        english.Keys.Except(used).Should().BeEmpty("unused texts must be removed from both files");
    }

    [Fact]
    public void TextsOfTheCoreAreNotDuplicated()
    {
        var core = CoreEntries(null).Values.Select(v => v.Trim()).ToHashSet();

        Entries(null).Values.Where(v => core.Contains(v.Trim())).Should().BeEmpty("reuse the core translation (C[\"Key\"]) instead");
    }

    [Fact]
    public void EveryCoreKeyTheSourceUsesExistsInEnglishAndGerman()
    {
        var english = CoreEntries(null);
        var german = CoreEntries("de");

        var used = LiteralsIn(CoreKeyPattern());

        used.Except(english.Keys).Should().BeEmpty("unknown core keys");
        used.Except(german.Keys).Should().BeEmpty("core keys without German translation");
    }

    [Fact]
    public void GermanSatelliteAssembliesAreInTheBuildOutput()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "de");

        File.Exists(Path.Combine(folder, "BrickController2.Web.resources.dll")).Should().BeTrue();
        File.Exists(Path.Combine(folder, "BrickController2.resources.dll")).Should().BeTrue();
    }

    [Fact]
    public void NoTwoKeysDifferOnlyInCase()
    {
        // the resource compiler drops one of two keys that differ only in case, so the source files must not have such pairs
        foreach (var file in new[] { "Strings.resx", "Strings.de.resx" })
        {
            var path = Path.Combine(SourceRoot(), "BrickController2.Web", "Resources", file);
            var names = System.Xml.Linq.XDocument.Load(path).Descendants("data").Select(d => (string)d.Attribute("name")!).ToList();

            names.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).Should().BeEmpty(file);
            names.Should().OnlyHaveUniqueItems(file);
        }
    }
}
