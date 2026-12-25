// Tests of WebAuth (cookie signing, expiry, regeneration, throttling), TokenStore, CommandLine and HostSettings.
using System;
using System.IO;
using BrickController2.Host;
using BrickController2.Linux.Composition;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// A clock the tests can move.
/// </summary>
internal sealed class FakeTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan span) => _now += span;

    public override DateTimeOffset GetUtcNow() => _now;
}

public class WebAuthTests
{
    [Fact]
    public void IssuedCookieIsValidAndTamperedOnesAreNot()
    {
        var auth = new WebAuth("secret", true);
        var cookie = auth.IssueCookie();

        auth.CookieValid(cookie).Should().BeTrue();
        auth.CookieValid(cookie + "0").Should().BeFalse();
        auth.CookieValid("1.AAAA").Should().BeFalse();
        auth.CookieValid(null).Should().BeFalse();
        auth.CookieValid("garbage").Should().BeFalse();
    }

    [Fact]
    public void CookieExpiresAfterSevenDays()
    {
        var time = new FakeTime();
        var auth = new WebAuth("secret", true, time);
        var cookie = auth.IssueCookie();

        time.Advance(TimeSpan.FromDays(6));
        auth.CookieValid(cookie).Should().BeTrue();
        time.Advance(TimeSpan.FromDays(2));
        auth.CookieValid(cookie).Should().BeFalse();
    }

    [Fact]
    public void ReplacingTheTokenInvalidatesCookies()
    {
        var auth = new WebAuth("one", true);
        var cookie = auth.IssueCookie();

        auth.SetToken("two");

        auth.CookieValid(cookie).Should().BeFalse();
        auth.TokenMatches("one").Should().BeFalse();
        auth.TokenMatches("two").Should().BeTrue();
        auth.CookieValid(auth.IssueCookie()).Should().BeTrue();
    }

    [Fact]
    public void WhileNotRequiredEverythingIsAllowedAndSwitchingOnKeepsIssuedCookies()
    {
        var auth = new WebAuth("secret", false);
        var cookie = auth.IssueCookie();

        auth.Required.Should().BeFalse();
        auth.CookieValid(null).Should().BeTrue();

        auth.SetRequired(true);

        auth.CookieValid(null).Should().BeFalse();
        auth.CookieValid(cookie).Should().BeTrue("the browser that switched it on got this cookie");
        auth.TokenMatches("whatever").Should().BeFalse();
        auth.TokenMatches("secret").Should().BeTrue();
    }

    [Fact]
    public void FiveFailuresPerMinuteThrottleTheClient()
    {
        var time = new FakeTime();
        var auth = new WebAuth("secret", true, time);

        for (var i = 0; i < 4; i++)
        {
            auth.RecordFailure("1.2.3.4");
        }

        auth.IsThrottled("1.2.3.4").Should().BeFalse();
        auth.RecordFailure("1.2.3.4");
        auth.IsThrottled("1.2.3.4").Should().BeTrue();
        auth.IsThrottled("5.6.7.8").Should().BeFalse("other clients are not affected");

        time.Advance(TimeSpan.FromSeconds(61));
        auth.IsThrottled("1.2.3.4").Should().BeFalse("the window slides");
    }
}

public class TokenStoreTests
{
    [Fact]
    public void CreatesA32ByteTokenOnceAndKeepsIt()
    {
        using var dir = new TempDir();
        var store = new TokenStore(dir.Path);

        var first = store.GetOrCreate();

        first.Length.Should().BeGreaterThanOrEqualTo(43);
        new TokenStore(dir.Path).GetOrCreate().Should().Be(first);
    }

    [Fact]
    public void TokenFileIsOnlyReadableByTheOwner()
    {
        using var dir = new TempDir();
        var store = new TokenStore(dir.Path);
        store.GetOrCreate();
        store.Regenerate(); // overwriting must keep the mode

        File.GetUnixFileMode(Path.Combine(dir.Path, "token")).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void RegenerateReplacesTheToken()
    {
        using var dir = new TempDir();
        var store = new TokenStore(dir.Path);
        var old = store.GetOrCreate();

        var fresh = store.Regenerate();

        fresh.Should().NotBe(old);
        store.GetOrCreate().Should().Be(fresh);
    }
}

public class CommandLineTests
{
    [Fact]
    public void ParsesAllOptions()
    {
        var cli = CommandLine.Parse(["--data-dir", "/d", "--url", "http://x:1", "--simulate", "--no-auth", "--require-token", "--show-token"]);

        cli.Error.Should().BeNull();
        cli.DataDir.Should().Be("/d");
        cli.Url.Should().Be("http://x:1");
        cli.Simulate.Should().BeTrue();
        cli.NoAuth.Should().BeTrue();
        cli.RequireToken.Should().BeTrue();
        cli.ShowToken.Should().BeTrue();
        cli.RegenerateToken.Should().BeFalse();
    }

    [Fact]
    public void UnknownAndIncompleteArgumentsAreErrors()
    {
        CommandLine.Parse(["--bogus"]).Error.Should().Contain("--bogus");
        CommandLine.Parse(["--url"]).Error.Should().Contain("--url");
    }

    [Theory]
    [InlineData("http://127.0.0.1:8790", true)]
    [InlineData("http://localhost:8790", true)]
    [InlineData("http://[::1]:8790", true)]
    [InlineData("http://0.0.0.0:8790", false)]
    [InlineData("http://192.168.0.5:8790", false)]
    [InlineData("http://127.0.0.1:1;http://0.0.0.0:2", false)]
    public void LoopbackDetection(string url, bool expected) => HostRunner.AllLoopback(url).Should().Be(expected);
}

public class HostSettingsTests
{
    [Fact]
    public void MissingFileYieldsDefaults()
    {
        using var dir = new TempDir();

        var settings = HostSettings.Load(Path.Combine(dir.Path, "settings.json"), out var problem);

        problem.Should().BeNull();
        settings.Web.Url.Should().Be("http://0.0.0.0:8790");
        settings.Web.RequireToken.Should().BeFalse("the access token is off by default");
        settings.Web.BlockEmbedding.Should().BeFalse("embedding is allowed by default");
        settings.Bluetooth.Adapter.Should().Be("hci0");
        settings.Bluetooth.Advertiser.Should().Be(AdvertiserKind.Auto);
    }

    [Fact]
    public void ValuesRoundTripAndPartialFilesKeepDefaults()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, """{ "bluetooth": { "advertiser": "mgmt" } }""");

        var settings = HostSettings.Load(path, out _);

        settings.Bluetooth.Advertiser.Should().Be(AdvertiserKind.Mgmt);
        settings.Web.Url.Should().Be("http://0.0.0.0:8790");
        settings.Web.BlockEmbedding.Should().BeFalse("a missing key keeps embedding allowed");

        settings.Web.Url = "http://127.0.0.1:9000";
        settings.Save(path);
        HostSettings.Load(path, out _).Web.Url.Should().Be("http://127.0.0.1:9000");
    }

    [Fact]
    public void BrokenFileIsReportedAndDefaultsUsed()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, "{ nope");

        var settings = HostSettings.Load(path, out var problem);

        problem.Should().Contain("settings.json");
        settings.Web.Url.Should().Be("http://0.0.0.0:8790");
    }
}
