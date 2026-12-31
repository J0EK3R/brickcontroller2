// Tests of the image validator with synthetic ESP32-S3 images.
using System;
using System.Security.Cryptography;
using System.Text;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class StickImageValidatorTests
{
    /// <summary>
    /// A merged image: ESP header (chip id, flash nibble) and, when asked, app descriptors at 0x20 (bootloader) and 0x10020 (application).
    /// </summary>
    internal static byte[] Image(ushort chip = 9, byte flashNibble = 3, string? appProject = "bc2-usb-advertiser", string appVersion = "v0.4.0", int length = 0x11000)
    {
        var image = new byte[length];
        image[0] = 0xE9;
        image[3] = (byte)(flashNibble << 4 | 0x0F);
        image[12] = (byte)(chip & 0xFF);
        image[13] = (byte)(chip >> 8);
        Descriptor(image, 0x20, "bootloader", "1");
        if (appProject is not null)
        {
            Descriptor(image, 0x10020, appProject, appVersion);
        }

        return image;
    }

    private static void Descriptor(byte[] image, int offset, string project, string version)
    {
        BitConverter.GetBytes(0xABCD5432u).CopyTo(image, offset);
        Encoding.ASCII.GetBytes(version).CopyTo(image, offset + 16);
        Encoding.ASCII.GetBytes(project).CopyTo(image, offset + 48);
    }

    private static string Sha(byte[] image) => Convert.ToHexString(SHA256.HashData(image));

    [Fact]
    public void Bc2ImageIsRecognisedWithItsDescriptor()
    {
        var info = StickImageValidator.Inspect(Image(), null);

        info.IsBc2Image.Should().BeTrue();
        info.BuildVersion.Should().Be("v0.4.0");
        info.ReleaseVersion.Should().Be(new Version(0, 4, 0));
        info.FlashBytes.Should().Be(8 * 1024 * 1024);
    }

    [Fact]
    public void DevelopmentBuildTextIsNoReleaseVersion()
    {
        var info = StickImageValidator.Inspect(Image(appVersion: "v0.1.0-21-g4342d39"), null);

        info.IsBc2Image.Should().BeTrue();
        info.BuildVersion.Should().Be("v0.1.0-21-g4342d39");
        info.ReleaseVersion.Should().BeNull();
    }

    [Fact]
    public void ImageWithoutAnApplicationDescriptorIsNotABc2Image()
    {
        var info = StickImageValidator.Inspect(Image(appProject: null), null);

        info.IsBc2Image.Should().BeFalse();
        info.ProjectName.Should().Be("bootloader"); // the bootloader descriptor alone does not make it ours
    }

    [Fact]
    public void ForeignApplicationIsNotABc2Image()
    {
        StickImageValidator.Inspect(Image(appProject: "esphome"), null).IsBc2Image.Should().BeFalse();
    }

    [Fact]
    public void MatchingChecksumIsAcceptedInAnyCase()
    {
        var image = Image();

        StickImageValidator.Inspect(image, Sha(image).ToLowerInvariant()).Sha256.Should().Be(Sha(image).ToLowerInvariant());
        StickImageValidator.Inspect(image, Sha(image)).Should().NotBeNull();
    }

    [Fact]
    public void WrongChecksumIsRefused()
    {
        var act = () => StickImageValidator.Inspect(Image(), new string('0', 64));

        act.Should().Throw<StickToolException>().Which.Code.Should().Be("sha_mismatch");
    }

    [Fact]
    public void Esp32C3ImageIsRefused()
    {
        var act = () => StickImageValidator.Inspect(Image(chip: 5), null); // chip id 5 = ESP32-C3

        act.Should().Throw<StickToolException>().Which.Code.Should().Be("not_esp32s3");
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x7F)]
    public void ImageWithoutEspMagicIsRefused(byte first)
    {
        var image = Image();
        image[0] = first;

        var act = () => StickImageValidator.Inspect(image, null);

        act.Should().Throw<StickToolException>().Which.Code.Should().Be("invalid_image");
    }

    [Fact]
    public void EmptyTooShortAndTooBigImagesAreRefused()
    {
        foreach (var image in new[] { Array.Empty<byte>(), new byte[] { 0xE9, 1, 2 }, new byte[StickImageValidator.MaxBytes + 1] })
        {
            var act = () => StickImageValidator.Inspect(image, null);
            act.Should().Throw<StickToolException>().Which.Code.Should().Be("invalid_image");
        }
    }

    [Theory]
    [InlineData(3, 8, true)] // 8 MB image on 8 MB flash
    [InlineData(3, 4, false)] // 8 MB image on 4 MB flash
    [InlineData(2, 4, true)] // 4 MB image on 4 MB flash
    [InlineData(2, 8, true)]
    [InlineData(2, 0, false)] // unknown flash size is refused
    public void FlashSizeOfTheTargetMustFit(byte imageNibble, int targetMb, bool fits)
    {
        var info = StickImageValidator.Inspect(Image(flashNibble: imageNibble), null);

        var act = () => StickImageValidator.CheckFits(info, targetMb * 1024L * 1024);

        if (fits)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<StickToolException>().Which.Code.Should().Be("flash_too_small");
        }
    }

    [Theory]
    [InlineData("0.4.0", 0, 4, 0)]
    [InlineData("v1.12.3", 1, 12, 3)]
    public void PlainVersionsParse(string text, int major, int minor, int patch) => StickVersions.TryParse(text).Should().Be(new Version(major, minor, patch));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v0.1.0-21-g4342d39")]
    [InlineData("0.4")]
    public void OtherTextsAreNoVersion(string? text) => StickVersions.TryParse(text).Should().BeNull();
}
