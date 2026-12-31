// Tests of the sysfs based stick locator on a fake sysfs / dev tree.
using System;
using System.IO;
using System.Linq;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class LinuxStickLocatorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bc2-sys").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// Creates ttyX with a USB parent that has the given ids, like the kernel does (tty/ttyX/device -> usb interface, its parent is the USB device).
    /// </summary>
    private void AddTty(string name, string vid, string pid, string? serial = null)
    {
        // the layout of the kernel: the tty directory lives below the USB interface, /sys/class/tty/<name> is a link to it and
        // its "device" link points (relative) to the interface
        var usbDevice = Path.Combine(_root, "devices", name);
        var usbInterface = Path.Combine(usbDevice, name + ":1.0");
        var tty = Path.Combine(usbInterface, "tty", name);
        Directory.CreateDirectory(tty);
        File.WriteAllText(Path.Combine(usbDevice, "idVendor"), vid + "\n");
        File.WriteAllText(Path.Combine(usbDevice, "idProduct"), pid + "\n");
        if (serial is not null)
        {
            File.WriteAllText(Path.Combine(usbDevice, "serial"), serial + "\n");
        }

        Directory.CreateSymbolicLink(Path.Combine(tty, "device"), "../../../" + name + ":1.0");
        Directory.CreateDirectory(Path.Combine(_root, "sys"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "sys", name), tty);
    }

    private LinuxStickLocator Create() => new(Path.Combine(_root, "sys"), Path.Combine(_root, "dev"));

    [Fact]
    public void OnlyTheStickIdentityIsACandidate()
    {
        AddTty("ttyACM0", "2fe3", "0100"); // the nRF52840 sniffer dongle (Zephyr ids) that must never be opened
        AddTty("ttyACM3", "1915", "c00a"); // another Nordic CDC device
        AddTty("ttyACM1", "303a", "1001", "9C:CC:01:E0:5E:1C");
        AddTty("ttyUSB0", "0403", "6001");

        var candidates = Create().FindCandidates();

        candidates.Select(c => c.Port).Should().Equal(Path.Combine(_root, "dev", "ttyACM1"));
        candidates[0].Serial.Should().Be("9C:CC:01:E0:5E:1C");
    }

    [Fact]
    public void NonSerialNodesAreIgnoredAndPortsAreSorted()
    {
        AddTty("ttyACM2", "303A", "1001");
        AddTty("ttyACM1", "303a", "1001");
        AddTty("ttyS0", "303a", "1001"); // not a USB serial name

        Create().ListCandidatePortNames().Select(Path.GetFileName).Should().Equal("ttyACM1", "ttyACM2");
    }

    [Fact]
    public void ByIdLinkNameIsReported()
    {
        AddTty("ttyACM1", "303a", "1001");
        var byId = Path.Combine(_root, "dev", "serial", "by-id");
        Directory.CreateDirectory(byId);
        File.WriteAllText(Path.Combine(_root, "dev", "ttyACM1"), string.Empty);
        File.CreateSymbolicLink(Path.Combine(byId, "usb-Espressif_x-if00"), "../../ttyACM1");

        Create().FindCandidates().Single().ById.Should().Be("usb-Espressif_x-if00");
    }

    [Fact]
    public void MissingSysfsMeansNoCandidate()
    {
        new LinuxStickLocator(Path.Combine(_root, "nothing"), _root).FindCandidates().Should().BeEmpty();
    }

    [Fact]
    public void EnumeratingCandidatesCreatesTransportsWithoutOpeningThem()
    {
        AddTty("ttyACM1", "303a", "1001");

        var transports = Create().EnumerateCandidates().ToList();

        transports.Should().ContainSingle().Which.Name.Should().EndWith("ttyACM1");
        transports.ForEach(t => t.Dispose());
    }

    private const string Old = "9C:CC:01:E0:5E:1C";
    private const string New = "70:AF:09:DF:54:68";

    private LinuxStickLocator Create(string? preferred) => new(Path.Combine(_root, "sys"), Path.Combine(_root, "dev"), () => preferred);

    private static string[] Names(LinuxStickLocator locator) => locator.ListCandidatePortNames().Select(Path.GetFileName).ToArray()!;

    [Fact]
    public void WithoutAPreferenceTheOrderIsByMacNotByPort()
    {
        AddTty("ttyACM0", "303a", "1001", Old);
        AddTty("ttyACM2", "303a", "1001", New);

        // the stick with the lower MAC comes first although its tty has the higher number
        Names(Create(null)).Should().Equal("ttyACM2", "ttyACM0");
        Create(null).FindCandidates().Select(c => Path.GetFileName(c.Port)).Should().Equal("ttyACM0", "ttyACM2"); // the list for the UI stays by port
    }

    [Fact]
    public void RenumberingTheTtysDoesNotChangeTheChoice()
    {
        AddTty("ttyACM0", "303a", "1001", Old);
        AddTty("ttyACM2", "303a", "1001", New);
        Names(Create(null)).Should().Equal("ttyACM2", "ttyACM0");

        // replug: the kernel hands out other numbers
        Directory.Delete(Path.Combine(_root, "devices"), recursive: true);
        Directory.Delete(Path.Combine(_root, "sys"), recursive: true);
        AddTty("ttyACM0", "303a", "1001", New);
        AddTty("ttyACM3", "303a", "1001", Old);

        Names(Create(null)).Should().Equal("ttyACM0", "ttyACM3"); // still the lower MAC first: now it is ttyACM0
    }

    [Fact]
    public void PreferredStickIsTheOnlyOneTheConnectionMayOpen()
    {
        AddTty("ttyACM0", "303a", "1001", New);
        AddTty("ttyACM2", "303a", "1001", Old);

        Names(Create(Old)).Should().Equal("ttyACM2");
        Names(Create(Old.ToLowerInvariant())).Should().Equal("ttyACM2"); // any case
        Create(Old).EnumerateCandidates().Select(t => Path.GetFileName(t.Name)).Should().Equal("ttyACM2");
        Create(Old).FindCandidates().Should().HaveCount(2); // the list for the UI still shows both
    }

    [Fact]
    public void MissingPreferredStickMeansNoCandidateAtAll()
    {
        AddTty("ttyACM0", "303a", "1001", New);

        Names(Create(Old)).Should().BeEmpty();
        Create(Old).PreferredId.Should().Be(Old);
    }

    [Fact]
    public void ReservedStickIsNotEnumeratedUntilTheHandleIsDisposed()
    {
        AddTty("ttyACM0", "303a", "1001", New);
        AddTty("ttyACM2", "303a", "1001", Old);
        var locator = Create(null);

        var handle = locator.Reserve(New.ToLowerInvariant());

        locator.IsReserved(New).Should().BeTrue();
        Names(locator).Should().Equal("ttyACM2");
        locator.FindCandidates().Should().HaveCount(2); // the UI list keeps it (as "flashing")
        handle.Dispose();
        handle.Dispose(); // a second dispose changes nothing
        Names(locator).Should().Equal("ttyACM0", "ttyACM2"); // New (ttyACM0) has the lower MAC again
        locator.IsReserved(New).Should().BeFalse();
    }

    [Fact]
    public void TwoReservationsOfTheSameStickNeedTwoDisposes()
    {
        AddTty("ttyACM0", "303a", "1001", New);
        var locator = Create(null);
        var first = locator.Reserve(New);
        var second = locator.Reserve(New);

        first.Dispose();

        locator.IsReserved(New).Should().BeTrue();
        second.Dispose();
        locator.IsReserved(New).Should().BeFalse();
    }

    [Fact]
    public void SticksWithoutAMacAreListedLastAndCannotBePreferred()
    {
        AddTty("ttyACM0", "303a", "1001"); // no serial
        AddTty("ttyACM1", "303a", "1001", New);

        Names(Create(null)).Should().Equal("ttyACM1", "ttyACM0");
        Names(Create(New)).Should().Equal("ttyACM1");
    }

    [Theory]
    [InlineData("70:AF:09:DF:54:68", "70:AF:09:DF:54:68")]
    [InlineData("70:af:09:df:54:68", "70:AF:09:DF:54:68")]
    [InlineData("70-af-09-df-54-68", "70:AF:09:DF:54:68")]
    [InlineData("70af09df5468", "70:AF:09:DF:54:68")]
    [InlineData("", null)]
    [InlineData("70:AF:09:DF:54", null)]
    [InlineData("70:AF:09:DF:54:6G", null)]
    [InlineData("usb-Espressif_x-if00", null)]
    [InlineData(null, null)]
    public void MacNormalisation(string? text, string? expected) => StickSelection.NormalizeMac(text).Should().Be(expected);
}
