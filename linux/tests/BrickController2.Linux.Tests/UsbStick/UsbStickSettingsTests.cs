// The settings row and the status line of the USB advertiser stick (English and German).
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BrickController2.Linux.UsbStick;
using BrickController2.UI.Services.Settings;
using BrickController2.Web.Services;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

[Collection("process-environment")]
public sealed class UsbStickSettingsTests
{
    private static UsbStickSettingsItem Row(Harness harness)
        => harness.Container.Resolve<System.Collections.Generic.IEnumerable<ISettingsItem>>().OfType<UsbStickSettingsItem>().Single();

    private static void In(string culture, System.Action action)
    {
        var old = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            action();
        }
        finally
        {
            CultureInfo.CurrentUICulture = old;
        }
    }

    [Fact]
    public async Task RowIsInTheUsbStickGroupAndOffByDefault()
    {
        using var harness = await Harness.CreateAsync();
        var row = Row(harness);

        row.GroupId.Should().Be("UsbStick");
        row.TitleKey.Should().Be("UsbAdvertiser");
        In("en", () => row.Value.Should().Be("Off"));
        In("en", () => row.Status.Should().Be("Not used: the kernel advertiser is used"));
        In("de", () => row.Status.Should().Be("Nicht verwendet: der Kernel-Advertiser wird genutzt"));
    }

    [Fact]
    public async Task StatusSaysWhetherAStickIsRequiredButMissing()
    {
        using var harness = await Harness.CreateAsync();
        var row = Row(harness);
        var service = harness.Container.Resolve<LinuxStickService>();

        service.Mode = LinuxUsbAdvertiserMode.Auto;
        try
        {
            In("en", () => row.Value.Should().Be("Automatic: stick if present"));
            In("en", () => row.Status.Should().Be("No stick found (using the kernel advertiser)"));

            service.Mode = LinuxUsbAdvertiserMode.Only;
            In("en", () => row.Status.Should().Be("Stick required but not found"));
            In("de", () => row.Status.Should().Be("Stick erforderlich, aber nicht gefunden"));
            In("de", () => row.Value.Should().Be("Nur Stick"));
        }
        finally
        {
            service.Mode = LinuxUsbAdvertiserMode.Off;
        }
    }

    [Fact]
    public async Task RowRaisesChangeNotificationsWhenTheStickChanges()
    {
        using var harness = await Harness.CreateAsync();
        var row = Row(harness);
        var changed = new System.Collections.Generic.List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.Attach();
        var service = harness.Container.Resolve<LinuxStickService>();

        service.Mode = LinuxUsbAdvertiserMode.Auto;
        service.Mode = LinuxUsbAdvertiserMode.Off;

        changed.Should().Contain(["Value", "Status"]);
        row.Detach();
    }
}
