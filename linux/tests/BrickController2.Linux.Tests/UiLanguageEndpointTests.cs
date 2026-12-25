// Tests of POST /settings/language and of the language of the pages the host serves.
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The language endpoint (guards, persistence, live change) and the language of the served documents.
/// </summary>
[Collection("process-environment")]
public class UiLanguageEndpointTests
{
    private static Task<HttpResponseMessage> PostLanguage(RunningHost host, string body, string? cookie = null, bool withOrigin = true, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Post, "/settings/language")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (withOrigin)
        {
            request.Headers.Add("Origin", $"http://127.0.0.1:{host.Port}");
        }

        return host.Client.SendAsync(request);
    }

    private static async Task<string> PageAsync(RunningHost host, string path, string? acceptLanguage = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (acceptLanguage is not null)
        {
            request.Headers.Add("Accept-Language", acceptLanguage);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await (await host.Client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task OnlyPostWithTheOwnOriginIsAccepted()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);

        (await PostLanguage(host, "language=de", method: HttpMethod.Get)).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await PostLanguage(host, "language=de", withOrigin: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var foreign = new HttpRequestMessage(HttpMethod.Post, "/settings/language") { Content = new StringContent("language=de", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded") };
        foreign.Headers.Add("Origin", "http://evil.example");
        (await host.Client.SendAsync(foreign)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        File.Exists(Path.Combine(host.DataDir, "settings.json")).Should().BeFalse("a refused post changes nothing");
    }

    [Theory]
    [InlineData("language=klingon")]
    [InlineData("language=")]
    [InlineData("other=de")]
    public async Task UnknownValuesAreRejected(string body)
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);

        (await PostLanguage(host, body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        File.Exists(Path.Combine(host.DataDir, "settings.json")).Should().BeFalse();
    }

    [Fact]
    public async Task TheSessionGuardAppliesWhileTheLoginIsRequired()
    {
        await using var host = await RunningHost.StartAsync();

        (await PostLanguage(host, "language=de")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var cookie = await host.LoginAsync();
        (await PostLanguage(host, "language=de", cookie)).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task ChoicePersistsAndChangesTheNextPageWithoutRestart()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);
        (await PageAsync(host, "/devices")).Should().Contain("<html lang=\"en\"");

        var response = await PostLanguage(host, "language=de");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be("/settings/appearance?language=changed");
        File.ReadAllText(Path.Combine(host.DataDir, "settings.json")).Should().Contain("\"Language\": \"de\"");
        (await PageAsync(host, "/devices")).Should().Contain("<html lang=\"de\"");
        (await PageAsync(host, "/devices", "en-US")).Should().Contain("<html lang=\"de\"", "the explicit choice beats the browser");

        await PostLanguage(host, "language=en");
        (await PageAsync(host, "/devices", "de")).Should().Contain("<html lang=\"en\"");
    }

    [Fact]
    public async Task SystemFollowsEachBrowserOnItsOwn()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false);
        await PostLanguage(host, "language=system");

        (await PageAsync(host, "/devices", "de-AT,de;q=0.9")).Should().Contain("<html lang=\"de\"");
        (await PageAsync(host, "/devices", "fr")).Should().Contain("<html lang=\"en\"");
        (await PageAsync(host, "/devices", "hu")).Should().Contain("<html lang=\"en\"");
        (await PageAsync(host, "/devices")).Should().Contain("<html lang=\"en\"");
    }

    [Fact]
    public async Task OldSettingsFileWithoutTheKeyStartsOnSystem()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false, settingsJson: """{ "web": { "requireToken": false } }""");

        (await PageAsync(host, "/devices", "de")).Should().Contain("<html lang=\"de\"");
        (await PageAsync(host, "/devices", "en")).Should().Contain("<html lang=\"en\"");
    }

    [Fact]
    public async Task SettingsFileLanguageIsUsedAtStart()
    {
        await using var host = await RunningHost.StartAsync(requireToken: false, settingsJson: """{ "web": { "language": "de" } }""");

        (await PageAsync(host, "/devices", "en")).Should().Contain("<html lang=\"de\"");
    }

    [Fact]
    public async Task LoginPageFollowsTheLanguage()
    {
        await using var host = await RunningHost.StartAsync();

        var german = await PageAsync(host, "/login", "de-DE,de;q=0.9");
        german.Should().Contain("<html lang=\"de\"").And.Contain("Zugriffstoken").And.Contain("Anmelden").And.NotContain("Access token");
        var english = await PageAsync(host, "/login", "fr");
        english.Should().Contain("<html lang=\"en\"").And.Contain("Access token").And.Contain("Log in");
        english.Should().Contain("<code>brickcontroller2 --show-token</code>");
    }

    [Fact]
    public async Task LoginErrorsAreTranslatedAndTheExplicitChoiceWins()
    {
        await using var host = await RunningHost.StartAsync(settingsJson: """{ "web": { "language": "de" } }""");

        var request = new HttpRequestMessage(HttpMethod.Post, "/login") { Content = new FormUrlEncodedContent([new("token", "nope")]) };
        request.Headers.Add("Origin", $"http://127.0.0.1:{host.Port}");
        request.Headers.Add("Accept-Language", "en-US");
        var response = await host.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Falsches Token.");
    }
}
