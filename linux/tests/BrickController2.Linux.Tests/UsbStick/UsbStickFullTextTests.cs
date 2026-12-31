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
    private static StickStatusSnapshot Status(LinuxUsbAdvertiserMode mode, bool full, int onKernel = 0) => new(
        mode, "connected", "/dev/ttyACM1", null, "0.4.0", "1.3", null, null, [], [],
        SetsInUse: full ? 16 : 3, SetsTotal: 16, Full: full, DevicesWithoutSlot: full ? 1 : 0, KernelAdvertisers: onKernel);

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
    [InlineData("en", StickRefusal.NoFreeSetOnly, "No free advertising slot on the USB stick (Only mode). Release a device or set the stick mode to Auto.")]
    [InlineData("de", StickRefusal.NoFreeSetOnly, "Kein freier Sendeplatz am USB-Stick (Modus nur Stick). Gerät freigeben oder den Stick-Modus auf Automatisch stellen.")]
    [InlineData("en", StickRefusal.NoFreeSetNoFallback, "No free advertising slot on the USB stick and no kernel advertiser either. Release a device.")]
    [InlineData("de", StickRefusal.NoFreeSetNoFallback, "Kein freier Sendeplatz am USB-Stick und auch kein Kernel-Advertiser verfügbar. Gerät freigeben.")]
    public void AFailedConnectGetsTheReasonOfItsOwnRefusal(string culture, StickRefusal refusal, string expected)
    {
        WithTexts(culture, L =>
        {
            UsbStickText.ConnectFailureReason(L, refusal).Should().Be(expected);
            var outcome = new ManualConnectResult(BrickController2.DeviceManagement.DeviceConnectionResult.Error, refusal);
            UsbStickText.ConnectError(L, "generic", outcome).Should().EndWith(expected).And.NotContain("generic");
        });
    }

    [Fact]
    public void WithoutAStickRefusalTheGenericErrorStays()
    {
        WithTexts("en", L =>
        {
            UsbStickText.ConnectFailureReason(L, StickRefusal.None).Should().BeNull();
            var outcome = new ManualConnectResult(BrickController2.DeviceManagement.DeviceConnectionResult.Error, StickRefusal.None);
            UsbStickText.ConnectError(L, "generic", outcome).Should().Be("generic");
        });
    }

    [Theory]
    [InlineData("en", "2 advertiser(s) run on the kernel advertiser, not on the stick.")]
    [InlineData("de", "2 Advertiser laufen über den Kernel-Advertiser, nicht über den Stick.")]
    public void TheHintCountsTheAdvertisersOnTheKernel(string culture, string expected)
    {
        WithTexts(culture, L =>
        {
            UsbStickText.ChoiceHint(L, Status(LinuxUsbAdvertiserMode.Auto, full: false, onKernel: 2)).Should().StartWith(expected);
            UsbStickText.ChoiceHint(L, Status(LinuxUsbAdvertiserMode.Auto, full: false, onKernel: 0)).Should().BeNull();
            UsbStickText.ChoiceHint(L, Status(LinuxUsbAdvertiserMode.Off, full: false, onKernel: 2)).Should().BeNull("with mode Off the kernel is the normal case");
        });
    }
}
