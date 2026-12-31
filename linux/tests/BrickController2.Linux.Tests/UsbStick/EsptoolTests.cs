// Tests of the esptool dialect handling and the esptool output parsers (outputs captured from the real tools).
using System;
using System.Linq;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class EsptoolTests
{
    // output of `esptool version` of esptool 5.7.0 and 4.14.0 (captured in temporary virtual environments)
    private const string V5Version = "esptool v5.7.0\n5.7.0";
    private const string V4Version = "esptool.py v4.14.0\n4.14.0";

    // output of `esptool flash_id` on the real ESP32-S3 stick (esptool 5.7.0, deprecated spelling), abridged where lines do not matter
    private static readonly string[] CapturedFlashId =
    [
        "esptool v5.7.0",
        "Serial port /dev/serial/by-id/usb-Espressif_USB_JTAG_serial_debug_unit_70:AF:09:DF:54:68-if00:",
        "Connecting...",
        "Detecting chip type... ESP32-S3",
        "Connected to ESP32-S3 on /dev/serial/by-id/usb-Espressif_USB_JTAG_serial_debug_unit_70:AF:09:DF:54:68-if00:",
        "Chip type:          ESP32-S3 (QFN56) (revision v0.2)",
        "Features:           Wi-Fi, BT 5 (LE), Dual Core + LP Core, 240MHz, Embedded Flash 8MB (GD)",
        "Crystal frequency:  40MHz",
        "USB mode:           USB-Serial/JTAG",
        "MAC:                70:af:09:df:54:68",
        "Detected flash size: 8MB",
        "Hard resetting via RTS pin...",
    ];

    [Theory]
    [InlineData(V5Version, EsptoolDialect.Hyphen, "5.7")]
    [InlineData(V4Version, EsptoolDialect.Underscore, "4.14")]
    [InlineData("esptool.py v3.3.2", EsptoolDialect.Underscore, "3.3")]
    [InlineData("esptool v6.0.1\n6.0.1", EsptoolDialect.Hyphen, "6.0")]
    [InlineData("", EsptoolDialect.Underscore, null)]
    [InlineData("command not found", EsptoolDialect.Underscore, null)]
    public void DialectFollowsTheVersionOutput(string output, EsptoolDialect dialect, string? version)
    {
        var set = EsptoolCommandSet.FromVersionOutput(output);

        set.Dialect.Should().Be(dialect);
        set.Version.Should().Be(version);
    }

    [Fact]
    public void WriteFlashUsesUnderscoresForEsptool4()
    {
        EsptoolCommandSet.FromVersionOutput(V4Version).WriteFlash("esp32s3", "/dev/ttyACM0", 460800, "0x0", "/x/fw.bin").Should().Equal(
            "--chip", "esp32s3", "--port", "/dev/ttyACM0", "--baud", "460800", "--before", "default_reset", "--after", "hard_reset", "write_flash", "0x0", "/x/fw.bin");
    }

    [Fact]
    public void WriteFlashUsesHyphensForEsptool5()
    {
        EsptoolCommandSet.FromVersionOutput(V5Version).WriteFlash("esp32s3", "/dev/ttyACM0", 460800, "0x0", "/x/fw.bin").Should().Equal(
            "--chip", "esp32s3", "--port", "/dev/ttyACM0", "--baud", "460800", "--before", "default-reset", "--after", "hard-reset", "write-flash", "0x0", "/x/fw.bin");
    }

    [Theory]
    [InlineData(EsptoolDialect.Underscore, "default_reset", "no_reset", "flash_id")]
    [InlineData(EsptoolDialect.Hyphen, "default-reset", "no-reset", "flash-id")]
    public void FlashIdLeavesTheChipAloneAfterwards(EsptoolDialect dialect, string before, string after, string command)
    {
        EsptoolCommandSet.Of(dialect).FlashId("esp32s3", "/dev/ttyACM0", 115200).Should().Equal(
            "--chip", "esp32s3", "--port", "/dev/ttyACM0", "--baud", "115200", "--before", before, "--after", after, command);
    }

    [Theory]
    [InlineData(EsptoolDialect.Underscore, "merge_bin")]
    [InlineData(EsptoolDialect.Hyphen, "merge-bin")]
    public void MergeBinNamesTheCommandInTheDialect(EsptoolDialect dialect, string command)
    {
        EsptoolCommandSet.Of(dialect).MergeBin("esp32s3", "out.bin", ["0x0", "a.bin", "0x8000", "b.bin"]).Should().Equal(
            "--chip", "esp32s3", command, "-o", "out.bin", "0x0", "a.bin", "0x8000", "b.bin");
    }

    [Fact]
    public void NoArgumentListContainsAFlashSize()
    {
        var set = EsptoolCommandSet.Of(EsptoolDialect.Hyphen);

        set.WriteFlash("esp32s3", "p", 1, "0x0", "f").Concat(set.FlashId("esp32s3", "p", 1)).Should().NotContain("--flash-size").And.NotContain("--flash_size");
    }

    [Fact]
    public void ChipInfoIsReadFromTheCapturedOutput()
    {
        var info = StickEsptoolOutput.ParseChipInfo(CapturedFlashId);

        info.Chip.Should().Be("ESP32-S3");
        info.IsEsp32S3.Should().BeTrue();
        info.Mac.Should().Be("70:AF:09:DF:54:68"); // esptool prints lower case, sysfs upper case
        info.FlashBytes.Should().Be(8 * 1024 * 1024);
    }

    [Fact]
    public void ChipInfoWithoutTheDetectingLineIsReadToo()
    {
        // an explicit --chip skips "Detecting chip type"; esptool 4 says "Chip is" instead of "Chip type:"
        var info = StickEsptoolOutput.ParseChipInfo(["esptool.py v4.14.0", "Chip is ESP32-S3 (revision v0.2)", "MAC: 70:af:09:df:54:68", "Detected flash size: 4MB"]);

        info.IsEsp32S3.Should().BeTrue();
        info.FlashBytes.Should().Be(4 * 1024 * 1024);
    }

    [Fact]
    public void MissingLinesGiveAnEmptyInfo()
    {
        var info = StickEsptoolOutput.ParseChipInfo(["Connecting......", "A fatal error occurred: Failed to connect"]);

        info.Should().Be(new StickChipInfo(null, null, 0));
        info.IsEsp32S3.Should().BeFalse();
    }

    [Theory]
    [InlineData("A fatal error occurred: This chip is ESP32-C3 not ESP32-S3. Wrong --chip argument?", "ESP32-C3")]
    [InlineData("A fatal error occurred: Wrong --chip argument", "unknown")]
    public void WrongChipIsRecognised(string line, string chip)
    {
        StickEsptoolOutput.FindWrongChip(["Connecting...", line]).Should().Be(chip);
    }

    [Fact]
    public void NoComplaintGivesNull() => StickEsptoolOutput.FindWrongChip(CapturedFlashId).Should().BeNull();

    [Theory]
    [InlineData("Writing at 0x00010000... (12 %)", true)]
    [InlineData("Erasing flash (this may take a while)...", true)]
    [InlineData("Flash will be erased from 0x00000000 to 0x0007ffff...", true)] // the erase runs inside the begin command, before any "Writing at"
    [InlineData("Compressed 535296 bytes to 301234...", true)]
    [InlineData("Wrote 535296 bytes at 0x00000000 in 5.1 seconds", true)]
    [InlineData("Connecting....", false)]
    [InlineData("A fatal error occurred: Failed to connect to ESP32-S3: Timed out waiting for packet header", false)]
    public void WritingStartedIsSeenAsSoonAsEsptoolBeginsToErase(string line, bool started)
        => StickEsptoolOutput.WritingStarted(["esptool v5.0", line]).Should().Be(started);

    [Theory]
    [InlineData("Writing at 0x00010000... (12 %)", 12)] // esptool 4
    [InlineData("Writing at 0x00020000 [=====>    ]  42.5% 100/200 bytes...", 43)] // esptool 5 style with a bar
    [InlineData("Writing at 0x00000000... (100 %)", 100)]
    public void ProgressIsRead(string line, int percent) => StickEsptoolOutput.ParseProgress(line).Should().Be(percent);

    [Theory]
    [InlineData("Wrote 548864 bytes (300000 compressed) at 0x00000000 in 4.1 seconds")]
    [InlineData("Hard resetting via RTS pin...")]
    [InlineData("Writing at 0x00010000... (140 %)")]
    public void OtherLinesAreNoProgress(string line) => StickEsptoolOutput.ParseProgress(line).Should().BeNull();

    [Fact]
    public void DeprecationNotesAreSeparated()
    {
        var lines = new[] { "Warning: Deprecated: Command 'write_flash' is deprecated. Use 'write-flash' instead.", "Wrote 1 bytes" };

        StickEsptoolOutput.IsDeprecationNote(lines[0]).Should().BeTrue();
        StickEsptoolOutput.WithoutDeprecationNotes(lines).Should().Equal("Wrote 1 bytes");
    }
}
