// Texts of the "stick full" case (English and German): status line, hint and the reason appended to a failed connect.
using System;
using System.Globalization;
using BrickController2.Linux.UsbStick;
using BrickController2.Web.Resources;
using BrickController2.Web.Services;
using Autofac;
using FluentAssertions;
using Microsoft.Extensions.Localization;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

[Collection("process-environment")]
public sealed class UsbStickFullTextTests
{
    private static StickStatusSnapshot Status(LinuxUsbAdvertiserMode mode, bool full, DateTimeOffset? lastNoSlot = null) => new(
        mode, "connected", "/dev/ttyACM1", null, "0.4.0", "1.3", null, null, [], [],
        SetsInUse: full ? 16 : 3, SetsTotal: 16, Full: full, DevicesWithoutSlot: full ? 1 : 0, LastNoSlotUtc: lastNoSlot);

    private static void WithTexts(string culture, Action<IStringLocalizer<Strings>> check)
    {
        var previous = CultureInfo.CurrentUICulture;
        var harness = Harness.CreateAsync().GetAwaiter().GetResult();
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            check(harness.Container.Resolve<IStringLocalizer<Strings>>());
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            harness.Dispose();
        }
    }

    [Theory]
    [InlineData("en", "No free advertising slot on the stick (16 of 16 in use)")]
    [InlineData("de", "Kein freier Sendeplatz am Stick (16 von 16 belegt)")]
    public void TheStatusLineSaysThatTheStickIsFull(string culture, string expected)
    {
        WithTexts(culture, L =>
        {
            UsbStickText.Describe(L, Status(LinuxUsbAdvertiserMode.Auto, full: true)).Should().Be(expected);
            UsbStickText.Describe(L, Status(LinuxUsbAdvertiserMode.Auto, full: false)).Should().NotContain(expected);
        });
    }

    [Theory]
    [InlineData("en", LinuxUsbAdvertiserMode.Auto, "use the kernel advertiser")]
    [InlineData("en", LinuxUsbAdvertiserMode.Only, "cannot connect")]
    [InlineData("de", LinuxUsbAdvertiserMode.Auto, "nutzen den Kernel-Advertiser")]
    [InlineData("de", LinuxUsbAdvertiserMode.Only, "nicht verbinden")]
    public void TheHintNamesTheConsequenceOfTheMode(string culture, LinuxUsbAdvertiserMode mode, string expected)
    {
        WithTexts(culture, L =>
        {
            UsbStickText.ChoiceHint(L, Status(mode, full: true)).Should().Contain(expected);
            UsbStickText.ChoiceHint(L, Status(mode, full: false)).Should().BeNull();
        });
    }

    [Theory]
    [InlineData("en", "No free advertising slot on the USB stick (Only mode).")]
    [InlineData("de", "Kein freier Sendeplatz am USB-Stick (Modus nur Stick).")]
    public void AFailedConnectGetsTheReasonOnlyForARecentRefusal(string culture, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        WithTexts(culture, L =>
        {
            UsbStickText.ConnectFailureReason(L, Status(LinuxUsbAdvertiserMode.Only, full: true, now.AddSeconds(-3)), now).Should().Be(expected);
            UsbStickText.ConnectFailureReason(L, Status(LinuxUsbAdvertiserMode.Only, full: true, now.AddSeconds(-30)), now).Should().BeNull("too old");
            UsbStickText.ConnectFailureReason(L, Status(LinuxUsbAdvertiserMode.Only, full: false, now.AddSeconds(-3)), now).Should().BeNull("not full");
            UsbStickText.ConnectFailureReason(L, Status(LinuxUsbAdvertiserMode.Only, full: true), now).Should().BeNull("no refusal");
            UsbStickText.ConnectFailureReason(L, Status(LinuxUsbAdvertiserMode.Off, full: true, now), now).Should().BeNull("mode Off");
        });
    }
}
