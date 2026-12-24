// Tests of the platform services: JSON preferences, null infrared, host main thread.
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.Platform;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

public class JsonPreferencesServiceTests
{
    private enum Mode { Fast, Slow }

    [Fact]
    public void StoresAndReadsAllSupportedTypes()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "preferences.json");
        var prefs = new JsonPreferencesService(path);

        prefs.Set("flag", true);
        prefs.Set("count", 42);
        prefs.Set("ratio", 0.25f);
        prefs.Set("text", "hello");
        prefs.Set("mode", Mode.Slow);

        // a second instance proves the values were persisted
        var again = new JsonPreferencesService(path);
        again.Get<bool>("flag").Should().BeTrue();
        again.Get<int>("count").Should().Be(42);
        again.Get<float>("ratio").Should().Be(0.25f);
        again.Get<string>("text").Should().Be("hello");
        again.Get<Mode>("mode").Should().Be(Mode.Slow);
    }

    [Fact]
    public void MissingKeysYieldDefaultsAndContainsKeyIsFalse()
    {
        using var dir = new TempDir();
        var prefs = new JsonPreferencesService(Path.Combine(dir.Path, "p.json"));

        prefs.ContainsKey("x").Should().BeFalse();
        prefs.Get<int>("x").Should().Be(0);
        prefs.Get<string>("x").Should().BeEmpty();
        prefs.Get("x", 7).Should().Be(7);
    }

    [Fact]
    public void SectionsAreSeparateNamespaces()
    {
        using var dir = new TempDir();
        var prefs = new JsonPreferencesService(Path.Combine(dir.Path, "p.json"));

        prefs.Set("k", "a", "one");
        prefs.Set("k", "b", "two");

        prefs.Get<string>("k", "one").Should().Be("a");
        prefs.Get<string>("k", "two").Should().Be("b");
        prefs.ContainsKey("k").Should().BeFalse();
    }

    [Fact]
    public void CorruptFileIsMovedAsideAndIgnored()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "p.json");
        File.WriteAllText(path, "{ this is not json");

        var prefs = new JsonPreferencesService(path);

        prefs.ContainsKey("anything").Should().BeFalse();
        File.Exists(path + ".corrupt").Should().BeTrue();
        prefs.Set("a", 1); // the service keeps working
        new JsonPreferencesService(path).Get<int>("a").Should().Be(1);
    }

    [Fact]
    public void UnsupportedTypeThrows()
    {
        using var dir = new TempDir();
        var prefs = new JsonPreferencesService(Path.Combine(dir.Path, "p.json"));

        var act = () => prefs.Set("d", 1.5);

        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public async Task ConcurrentWritesDoNotLoseOrCorruptData()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "p.json");
        var prefs = new JsonPreferencesService(path);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
            {
                prefs.Set($"k{t}-{i}", i);
            }
        })));

        var reloaded = new JsonPreferencesService(path);
        for (var t = 0; t < 8; t++)
        {
            reloaded.Get<int>($"k{t}-24").Should().Be(24);
        }
    }
}

public class SmallPlatformServiceTests
{
    [Fact]
    public async Task NullInfraredServiceReportsNothingSupported()
    {
        var ir = new NullInfraredService();

        ir.IsInfraredSupported.Should().BeFalse();
        ir.IsCarrierFrequencySupported(38000).Should().BeFalse();
        await ir.SendPacketAsync(38000, [1, 2, 3]); // must not throw
    }

    [Fact]
    public async Task HostMainThreadServiceRunsInline()
    {
        var service = new HostMainThreadService();
        var thread = -1;

        await service.RunOnMainThread(() => thread = Environment.CurrentManagedThreadId);

        service.IsOnMainThread.Should().BeTrue();
        thread.Should().Be(Environment.CurrentManagedThreadId);
    }
}
