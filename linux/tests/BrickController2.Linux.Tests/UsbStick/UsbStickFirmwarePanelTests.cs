// Render tests of the firmware panel (English and German) with two fake sticks, and the pure text helpers for every state and phase.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.Linux.UsbStick;
using BrickController2.Web.Components;
using BrickController2.Web.Resources;
using BrickController2.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

[Collection("process-environment")]
public sealed class UsbStickFirmwarePanelTests : IDisposable
{
    private const string NewMac = "70:AF:09:DF:54:68";

    private readonly StickRig _rig = new();
    private readonly string _bundled = Directory.CreateTempSubdirectory("bc2-panel").FullName;

    public void Dispose()
    {
        _rig.Dispose();
        Directory.Delete(_bundled, recursive: true);
    }

    /// <summary>
    /// Renders the panel with the stick services of the rig; everything else (texts) comes from a full test host.
    /// </summary>
    private async Task<string> RenderAsync(string language, string bundledVersion = "0.4.0", LinuxUsbAdvertiserMode mode = LinuxUsbAdvertiserMode.Auto)
    {
        _rig.Service.Mode = mode;
        File.WriteAllBytes(Path.Combine(_bundled, "fw.bin"), [0xE9]);
        File.WriteAllText(Path.Combine(_bundled, "manifest.json"),
            $$"""{"version":"{{bundledVersion}}","protocol":"1.3","chip":"esp32s3","flashSize":"8MB","sha256":"{{new string('0', 64)}}","file":"fw.bin"}""");
        using var harness = await Harness.CreateAsync();
        var flasher = new StickFlasher(_rig.Service, new StickFirmwareCatalog(() => _bundled), _rig.Folder, NullLoggerFactory.Instance, new FakeEsptool(), () => "/fake/esptool");
        var services = new ServiceCollection();
        services.AddSingleton(_rig.Service);
        services.AddSingleton(flasher);
        var layered = new Layered(services.BuildServiceProvider(), new AutofacServiceProvider(harness.Container));

        var previous = CultureInfo.CurrentUICulture;
        await using var renderer = new HtmlRenderer(layered, NullLoggerFactory.Instance);
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync<UsbStickFirmwarePanel>();
                return System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private sealed class Layered(IServiceProvider first, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => first.GetService(serviceType) ?? fallback.GetService(serviceType);
    }

    [Fact]
    public async Task ListsBothSticksWithMacPortAndState()
    {
        var fresh = _rig.PlugAt("/dev/ttyACM0", NewMac);
        fresh.Silent = true;
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac);
        await _rig.Service.RefreshSticksAsync();

        var html = await RenderAsync("en");

        html.Should().Contain("Stick firmware").And.Contain(StickRig.FirstMac).And.Contain(NewMac);
        html.Should().Contain("/dev/ttyACM0").And.Contain("/dev/ttyACM1");
        html.Should().Contain("In use for advertising: firmware").And.Contain("No BC2 firmware (the stick does not answer)");
        html.Should().Contain("data-badge=\"in-use\"").And.Contain("data-badge=\"chosen\"");
        html.Should().Contain("BC2 advertises through the chosen stick " + StickRig.FirstMac);
    }

    [Fact]
    public async Task NewStickOffersInstallAndBc2StickOffersReinstallAndUpdate()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac).Silent = true;
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac);
        await _rig.Service.RefreshSticksAsync();

        var html = await RenderAsync("en", bundledVersion: "0.4.0");

        Card(html, NewMac).Should().Contain("Install firmware").And.NotContain("Reinstall firmware").And.NotContain("data-action=\"update\"");
        Card(html, StickRig.FirstMac).Should().Contain("Reinstall firmware").And.Contain("Update to 0.4.0").And.Contain("data-action=\"clear-choice\"");
    }

    [Fact]
    public async Task NoUpdateIsOfferedWhenTheStickIsNotOlderThanTheBundledImage()
    {
        await _rig.Service.EnsureConnectedAsync(forceProbe: true);

        var html = await RenderAsync("en", bundledVersion: "0.1.0"); // the fake stick reports 0.1.0

        Card(html, StickRig.FirstMac).Should().Contain("Reinstall firmware").And.NotContain("data-action=\"update\"");
    }

    [Fact]
    public async Task WithTheUsbAdvertiserOffThePanelDoesNotClaimThatTheStickAdvertises()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac).Silent = true;
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac);
        await _rig.Service.EnsureConnectedAsync(forceProbe: true);

        var off = await RenderAsync("en", mode: LinuxUsbAdvertiserMode.Off);
        var auto = await RenderAsync("en", mode: LinuxUsbAdvertiserMode.Auto);

        off.Should().Contain("chosen, but the USB advertiser is off").And.NotContain("BC2 advertises through").And.NotContain("data-badge=\"in-use\"").And.NotContain("In use for advertising");
        auto.Should().Contain("BC2 advertises through the chosen stick").And.Contain("data-badge=\"in-use\"");
    }

    [Fact]
    public async Task TwoSticksWithoutAChoiceShowTheHint()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac).Silent = true;

        var html = await RenderAsync("en");

        html.Should().Contain("2 sticks are plugged in and none is chosen").And.Contain("lowest MAC address (" + NewMac + ")");
        html.Should().Contain("data-action=\"choose\"");
    }

    [Fact]
    public async Task GermanPanelIsTranslated()
    {
        _rig.PlugAt("/dev/ttyACM0", NewMac).Silent = true;
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac);
        await _rig.Service.RefreshSticksAsync();

        var html = await RenderAsync("de");

        html.Should().Contain("Stick-Firmware").And.Contain("wird zum Senden benutzt").And.Contain("Keine BC2-Firmware (der Stick antwortet nicht)");
        html.Should().Contain("Firmware installieren").And.Contain("Firmware neu installieren").And.Contain("Auf 0.4.0 aktualisieren");
        html.Should().Contain("Nach Updates suchen").And.Contain("Mitgelieferte Version 0.4.0");
        html.Should().NotContain("Install firmware").And.NotContain("Check for updates");
    }

    [Fact]
    public async Task NoStickShowsAMessageInsteadOfAList()
    {
        _rig.Unplug();

        var html = await RenderAsync("en");

        html.Should().Contain("id=\"stick-none\"").And.NotContain("stick-card");
    }

    /// <summary>
    /// The html of one stick card.
    /// </summary>
    private static string Card(string html, string mac)
    {
        var start = html.IndexOf($"data-mac=\"{mac}\"", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, $"a card for {mac} must exist");
        var next = html.IndexOf("stick-card", start + 10, StringComparison.Ordinal);
        return html[start..(next < 0 ? html.Length : next)];
    }

    // ------------------------------------------------------------------ the pure text helpers

    private static IStringLocalizer<Strings> Texts(string culture, out Harness harness)
    {
        harness = Harness.CreateAsync().GetAwaiter().GetResult();
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        return harness.Container.Resolve<IStringLocalizer<Strings>>();
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void EveryStateAndPhaseHasAText(string culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        var L = Texts(culture, out var harness);
        try
        {
            var candidate = new StickCandidate("/dev/ttyACM0", null, "303a", "1001", NewMac);
            foreach (var state in Enum.GetValues<StickCandidateState>())
            {
                var text = UsbStickText.StickState(L, new StickCandidateInfo(candidate, state, "0.4.0", "1.3", false));
                text.Should().NotBeNullOrWhiteSpace().And.NotContain("{0}");
            }

            foreach (var phase in Enum.GetValues<StickFlashPhase>())
            {
                UsbStickText.Phase(L, phase).Should().NotBeNullOrWhiteSpace();
            }

            foreach (var origin in Enum.GetValues<StickImageOrigin>())
            {
                UsbStickText.Origin(L, origin).Should().NotBeNullOrWhiteSpace();
            }

            foreach (var code in new[] { "esptool_missing", "sets_in_use", "flash_busy", "target_not_found", "target_ambiguous", "target_no_mac", "stick_busy", "not_esp32s3",
                "mac_mismatch", "flash_too_small", "precheck_failed", "flash_failed", "sha_mismatch", "invalid_image", "no_bundled_image", "release_unavailable", "needs_confirmation_overwrite" })
            {
                UsbStickText.Error(L, code, "RAW").Should().NotBe("RAW", code + " has a translated sentence");
            }

            UsbStickText.Error(L, "something_new", "RAW message").Should().Be("RAW message");
            foreach (var code in new[] { "ok", "no_checksum", "no_asset", "no_release", "offline", "rate_limited", "failed" })
            {
                UsbStickText.ReleaseCheck(L, new StickReleaseCheck(code, "x", new StickReleaseImage("v0.5.0", "a", "u", null), DateTimeOffset.UtcNow)).Should().NotBeNullOrWhiteSpace();
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            harness.Dispose();
        }
    }

    [Fact]
    public void ChoiceHintCoversEveryChoice()
    {
        var previous = CultureInfo.CurrentUICulture;
        var L = Texts("en", out var harness);
        try
        {
            StickStatusSnapshot Status(StickChoice choice) => new(LinuxUsbAdvertiserMode.Auto, "connected", null, null, null, null, null, null, [],
                [new StickCandidate("/dev/ttyACM0", null, "303a", "1001", NewMac), new StickCandidate("/dev/ttyACM1", null, "303a", "1001", StickRig.FirstMac)],
                PreferredId: NewMac, Choice: choice, ChosenId: NewMac);

            UsbStickText.ChoiceHint(L, Status(StickChoice.Automatic)).Should().BeNull();
            UsbStickText.ChoiceHint(L, Status(StickChoice.Pinned)).Should().Contain(NewMac);
            UsbStickText.ChoiceHint(L, Status(StickChoice.PinnedMissing)).Should().Contain("not plugged in");
            UsbStickText.ChoiceHint(L, Status(StickChoice.AutomaticMultiple)).Should().Contain("2 sticks").And.Contain(NewMac);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            harness.Dispose();
        }
    }

    [Fact]
    public void WithTheUsbAdvertiserOffNothingSaysTheStickAdvertises()
    {
        var previous = CultureInfo.CurrentUICulture;
        var L = Texts("en", out var harness);
        try
        {
            StickStatusSnapshot Status(StickChoice choice, LinuxUsbAdvertiserMode mode) => new(mode, "idle", null, null, null, null, null, null, [],
                [new StickCandidate("/dev/ttyACM0", null, "303a", "1001", NewMac)], PreferredId: NewMac, Choice: choice, ChosenId: NewMac);
            var inUse = new StickCandidateInfo(new StickCandidate("/dev/ttyACM0", null, "303a", "1001", NewMac), StickCandidateState.InUse, "0.4.0", "1.3", true);

            var pinnedOff = UsbStickText.ChoiceHint(L, Status(StickChoice.Pinned, LinuxUsbAdvertiserMode.Off));
            var pinnedAuto = UsbStickText.ChoiceHint(L, Status(StickChoice.Pinned, LinuxUsbAdvertiserMode.Auto));

            pinnedOff.Should().Contain("USB advertiser is off").And.Contain(NewMac).And.NotContain("BC2 advertises through");
            pinnedAuto.Should().Contain("BC2 advertises through the chosen stick");
            UsbStickText.ChoiceHint(L, Status(StickChoice.AutomaticMultiple, LinuxUsbAdvertiserMode.Off)).Should().Contain("USB advertiser is off").And.NotContain("lowest MAC");
            UsbStickText.StickState(L, inUse, LinuxUsbAdvertiserMode.Off).Should().NotContain("advertising");
            UsbStickText.StickState(L, inUse, LinuxUsbAdvertiserMode.Auto).Should().Contain("advertising");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            harness.Dispose();
        }
    }
}
