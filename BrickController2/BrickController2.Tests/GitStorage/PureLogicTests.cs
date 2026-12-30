// Tests of the pure parts: layout rules, redaction, serializer, state table, state store, settings validation, texts.
#pragma warning disable xUnit1051 // in-memory tests
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.GitStorage;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Layout;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Serialization;
using BrickController2.GitStorage.Settings;
using BrickController2.GitStorage.Sync;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.GitStorage;

public class RepoLayoutTests
{
    [Theory]
    [InlineData("Truck", "Truck")]
    [InlineData("Über Käfer", "Über Käfer")]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j#k", "a_b_c_d_e_f_g_h_i_j_k")]
    [InlineData("", "item")]
    [InlineData("   ", "item")]
    [InlineData("..hidden", "__hidden")]
    [InlineData("name. ", "name_")]
    [InlineData("car-1_x", "car-1_x")]
    public void Slugs_are_filesystem_safe(string name, string slug) => RepoLayout.MakeSlug(name).Should().Be(slug);

    [Fact]
    public void Emoji_and_long_names_are_handled()
    {
        RepoLayout.MakeSlug("🚗🚗").Should().Be("__");
        RepoLayout.MakeSlug(new string('x', 200)).Should().HaveLength(RepoLayout.MaxSlugLength);
        RepoLayout.MakeSlug(string.Concat(Enumerable.Repeat("🚗", 100))).Length.Should().BeLessThanOrEqualTo(RepoLayout.MaxSlugLength);
    }

    [Fact]
    public void Path_for_and_parse_are_inverse_and_only_the_two_patterns_are_items()
    {
        RepoLayout.PathFor(ItemKind.Creation, "a").Should().Be("bc2/creations/a.bc2c.json");
        RepoLayout.PathFor(ItemKind.Sequence, "b").Should().Be("bc2/sequences/b.bc2s.json");
        RepoLayout.TryParseItemPath("bc2/creations/a.bc2c.json", out var kind, out var slug).Should().BeTrue();
        (kind, slug).Should().Be((ItemKind.Creation, "a"));
        RepoLayout.TryParseItemPath("bc2/sequences/b.bc2s.json", out kind, out slug).Should().BeTrue();
        kind.Should().Be(ItemKind.Sequence);

        foreach (var other in new[] { "bc2/bc2.json", "bc2/creations/sub/a.bc2c.json", "bc2/creations/a.json", "bc2/sequences/a.bc2c.json", "bc2/creations/.bc2c.json", "x/creations/a.bc2c.json", "bc2/notes.txt" })
        {
            RepoLayout.TryParseItemPath(other, out _, out _).Should().BeFalse(other);
        }
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("LICENSE")]
    [InlineData("espblocks/sample/project.json")]
    [InlineData("bc2/../README.md")]
    [InlineData("bc2/./x")]
    [InlineData("bc2//x")]
    [InlineData("bc2\\x")]
    [InlineData("bc2/")]
    [InlineData("bc2")]
    [InlineData("BC2/x")]
    [InlineData("bc2x/x")]
    public void Guard_rejects_everything_outside_the_prefix(string path)
    {
        var act = () => RepoLayout.GuardWritePath(path);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Guard_accepts_our_paths() => RepoLayout.GuardWritePath(RepoLayout.PathFor(ItemKind.Creation, "Truck"));

    [Fact]
    public void Colliding_names_get_numbered_suffixes_also_case_insensitively()
    {
        var existing = new[] { "bc2/creations/car.bc2c.json" };
        RepoLayout.ChoosePath(ItemKind.Creation, "Car", Array.Empty<string>(), existing).Should().Be("bc2/creations/Car-2.bc2c.json", "a case-insensitive checkout would merge Car and car");
        RepoLayout.ChoosePath(ItemKind.Creation, "Car", new[] { "bc2/creations/Car.bc2c.json" }, Array.Empty<string>()).Should().Be("bc2/creations/Car-2.bc2c.json");
        RepoLayout.ChoosePath(ItemKind.Creation, "car", Array.Empty<string>(), existing).Should().Be("bc2/creations/car.bc2c.json", "the exact same path is a conflict for the user, not a rename");
    }
}

public class RedactorTests
{
    [Theory]
    [InlineData("failed with github_pat_11ABCDEFG0123456789_xyz here")]
    [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123456789 bad")]
    [InlineData("ghu_abcdefghijklmnop and ghr_abcdefghijklmnop and gho_abcdefghij and ghs_abcdefghij")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuv")]
    public void Token_shapes_are_removed(string text) => Redactor.Redact(text).Should().NotMatchRegex("(github_pat_|gh[pousr]_)[A-Za-z0-9_]{8,}").And.NotContain("abcdefghijklmnopqrstuv");

    [Fact]
    public void Exact_secrets_are_removed_too() => Redactor.Redact("code WDJB-MJHT used", "WDJB-MJHT").Should().Be("code *** used");

    [Fact]
    public void Plain_text_is_unchanged() => Redactor.Redact("Truck (local backup)").Should().Be("Truck (local backup)");
}

public class ItemSerializerTests
{
    private readonly GitStorageRig _rig = new();

    [Fact]
    public async Task Creation_export_is_indented_lf_without_bom_and_ends_with_one_newline()
    {
        var text = await _rig.Serializer.SerializeAsync(await _rig.AddCreationAsync("Truck", "Wave"));

        text.Should().StartWith("{\n  \"ct\": \"bc2c\",\n  \"p\": {");
        text.Should().NotContain("\r").And.NotStartWith("\uFEFF").And.EndWith("}\n").And.NotEndWith("\n\n");
        text.Split('\n').Count(l => l.Length == 0).Should().Be(1);
    }

    [Fact]
    public async Task Export_import_export_is_byte_identical_for_a_creation()
    {
        var creation = await _rig.AddCreationAsync("Truck", "Wave");
        var first = await _rig.Serializer.SerializeAsync(creation);

        var second = await _rig.Serializer.SerializeAsync(_rig.Serializer.ParseCreation(first));

        second.Should().Be(first);
        ItemSerializer.BlobSha(second).Should().Be(ItemSerializer.BlobSha(first));
    }

    [Fact]
    public async Task Export_import_export_is_byte_identical_for_a_sequence_with_fractions()
    {
        var sequence = await _rig.AddSequenceAsync("Wave", (0.1f, 100), (0.3333333f, 250), (-1f, 1));
        var first = await _rig.Serializer.SerializeAsync(sequence);

        var second = await _rig.Serializer.SerializeAsync(_rig.Serializer.ParseSequence(first));

        second.Should().Be(first);
    }

    [Fact]
    public async Task Reader_accepts_bom_crlf_and_the_compact_gzip_form()
    {
        var creation = await _rig.AddCreationAsync("Truck");
        var text = await _rig.Serializer.SerializeAsync(creation);

        _rig.Serializer.ParseCreation("\uFEFF" + text.Replace("\n", "\r\n")).Name.Should().Be("Truck");

        var compact = await new BrickController2.CreationManagement.Sharing.SharingManager<Creation>().ShareAsync(creation, compact: true);
        _rig.Serializer.ParseCreation(compact).Name.Should().Be("Truck");
    }

    [Fact]
    public void Garbage_and_wrong_type_are_reported_uniformly()
    {
        var act = () => _rig.Serializer.ParseCreation("not json");
        act.Should().Throw<InvalidOperationException>();
        var wrong = () => _rig.Serializer.ParseSequence("{\"ct\":\"bc2c\",\"p\":{\"Name\":\"x\"}}");
        wrong.Should().Throw<InvalidOperationException>();
    }
}

public class SyncStateCalculatorTests
{
    [Theory]
    [InlineData("L", "L", "L", SyncState.UpToDate)]
    [InlineData("L2", "L", "L", SyncState.ChangedLocally)]
    [InlineData("L", "L", "R", SyncState.ChangedInRepo)]
    [InlineData("L2", "L", "R", SyncState.Conflict)]
    [InlineData("X", "L", "X", SyncState.UpToDate)] // converged: both sides changed to the same content
    [InlineData("L", null, null, SyncState.NotInRepo)]
    [InlineData("L", null, "L", SyncState.UpToDate)]
    [InlineData("L", null, "R", SyncState.Conflict)] // unknown base, same name, different content
    [InlineData("L", "L", null, SyncState.DeletedInRepo)]
    [InlineData("L2", "L", null, SyncState.DeletedInRepo)]
    public void Every_row_of_the_table(string local, string? baseSha, string? remote, SyncState expected)
        => SyncStateCalculator.Compute(local, baseSha, remote, true).Should().Be(expected);

    [Fact]
    public void Without_a_remote_reading_the_state_is_unknown() => SyncStateCalculator.Compute("L", "L", "L", false).Should().Be(SyncState.Unknown);
}

public class SyncStateStoreTests
{
    [Fact]
    public void Links_survive_a_new_instance_and_repositories_are_isolated()
    {
        var env = new FakeEnvironment();
        var store = new SyncStateStore(env);
        store.Set("o/a@main", "bc2c:1", new LinkEntry("bc2/creations/x.bc2c.json", "sha", DateTimeOffset.UnixEpoch));

        var again = new SyncStateStore(env);

        again.Get("o/a@main", "bc2c:1")!.BaseSha.Should().Be("sha");
        again.Get("o/b@main", "bc2c:1").Should().BeNull();
        again.FindItemByPath("o/a@main", "bc2/creations/x.bc2c.json").Should().Be("bc2c:1");
        again.Remove("o/a@main", "bc2c:1");
        new SyncStateStore(env).Get("o/a@main", "bc2c:1").Should().BeNull();
    }

    [Fact]
    public void A_damaged_file_is_treated_as_empty()
    {
        var env = new FakeEnvironment();
        Directory.CreateDirectory(env.DataDirectory);
        File.WriteAllText(Path.Combine(env.DataDirectory, "git-storage-state.json"), "{ broken");

        new SyncStateStore(env).All("x").Should().BeEmpty();
    }

    [Fact]
    public void The_state_file_contains_no_secret()
    {
        var env = new FakeEnvironment();
        new SyncStateStore(env).Set("o/a@main", "bc2c:1", new LinkEntry("bc2/creations/x.bc2c.json", "sha", DateTimeOffset.UnixEpoch));

        File.ReadAllText(Path.Combine(env.DataDirectory, "git-storage-state.json")).Should().NotContain("token");
    }
}

public class SettingsLogicTests
{
    [Theory]
    [InlineData("J0EK3R/bc2-git-storage-test", "J0EK3R", "bc2-git-storage-test")]
    [InlineData("https://github.com/J0EK3R/repo.git", "J0EK3R", "repo")]
    [InlineData("https://github.com/J0EK3R/repo/", "J0EK3R", "repo")]
    [InlineData("  github.com/a/b.c  ", "a", "b.c")]
    public void Repository_input_is_parsed(string text, string owner, string name)
    {
        RepoRef.TryParse(text, out var repo).Should().BeTrue();
        repo.Should().Be(new RepoRef(owner, name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("justone")]
    [InlineData("a/b/c")]
    [InlineData("a b/c")]
    [InlineData("a/..")]
    [InlineData("-/ok space")]
    public void Bad_repository_input_is_rejected(string text) => RepoRef.TryParse(text, out _).Should().BeFalse();

    [Theory]
    [InlineData("", true)]
    [InlineData("main", true)]
    [InlineData("feature/x", true)]
    [InlineData("bad branch", false)]
    [InlineData("a..b", false)]
    [InlineData("/lead", false)]
    [InlineData("a~1", false)]
    public void Branch_validation(string text, bool ok) => GitBranchSettingsItem.IsValidBranch(text).Should().Be(ok);

    [Theory]
    [InlineData("github_pat_11AAAAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("short", false)]
    [InlineData("has space inside the token value", false)]
    public void Token_shape_check(string text, bool ok) => GitLoginSettingsItem.LooksLikeToken(text).Should().Be(ok);

    [Fact]
    public void Settings_keep_repository_and_branch_and_clear_them()
    {
        var settings = new GitStorageSettings(new FakePreferences());
        settings.Repository = new RepoRef("o", "r");
        settings.DefaultBranch = "trunk";

        settings.EffectiveBranch.Should().Be("trunk");
        settings.Branch = " dev ";
        settings.EffectiveBranch.Should().Be("dev");
        settings.Clear();
        settings.Repository.Should().BeNull();
        settings.EffectiveBranch.Should().BeEmpty();
    }

    [Fact]
    public void App_client_id_is_the_fixed_constant()
    {
        GitHubAppDefaults.ClientId.Should().Be("Iv23liqkYomiLB3qdq7H");
        GitHubAppDefaults.IsConfigured.Should().BeTrue();
        GitHubAppDefaults.InstallUrl.Should().Be("https://github.com/apps/brickcontroller2-storage/installations/new");
    }
}

public class TextsTests
{
    [Fact]
    public void German_and_hungarian_have_every_english_key()
    {
        var english = Keys("GitStorageResources.resx");
        english.Should().NotBeEmpty();
        Keys("GitStorageResources.de.resx").Should().BeEquivalentTo(english);
        Keys("GitStorageResources.hu.resx").Should().BeEquivalentTo(english);
    }

    [Fact]
    public void Lookup_uses_the_culture_and_falls_back_to_the_key()
    {
        new GitStorageTexts(() => new CultureInfo("de")).Get("Login").Should().Be("Anmeldung");
        new GitStorageTexts(() => new CultureInfo("hu")).Get("Login").Should().Be("Bejelentkezés");
        new GitStorageTexts(() => CultureInfo.InvariantCulture).Get("Login").Should().Be("Login");
        new GitStorageTexts(() => new CultureInfo("fr")).Get("Login").Should().Be("Login");
        new GitStorageTexts(() => new CultureInfo("de")).Get("no such key").Should().Be("no such key");
        new GitStorageTexts(() => CultureInfo.InvariantCulture).GroupHeader.Should().Be("Git storage");
    }

    [Fact]
    public void Format_texts_keep_their_placeholders_in_every_language()
    {
        foreach (var culture in new[] { "", "de", "hu" })
        {
            var texts = new GitStorageTexts(() => new CultureInfo(culture));
            texts.Format("Repository found: {0} ({1})", "o/r", "x").Should().Contain("o/r").And.Contain("x");
            texts.Format("Waiting for GitHub. Code: {0}", "ABCD").Should().Contain("ABCD");
        }
    }

    private static string[] Keys(string file)
    {
        var path = Directory.GetFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories).Length > 0 ? FindResx(file) : file;
        return System.Xml.Linq.XDocument.Load(path).Descendants("data").Select(d => (string)d.Attribute("name")!).OrderBy(k => k).ToArray();
    }

    // the resx files sit in the module project; walk up from the test binaries to the repository source
    private static string FindResx(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "BrickController2.GitStorage")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "BrickController2.GitStorage", "Resources", file);
    }
}
