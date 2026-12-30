using System;
using System.Linq;
using BrickController2.DeviceManagement.CaDA;
using BrickController2.DeviceManagement.JieStar;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.DeviceManagement.PowerBox;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.Protocols;
using FluentAssertions;
using Xunit;
using WinCaDA = BrickController2.Windows.PlatformServices.DeviceManagement.CaDA.CaDAPlatformService;
using WinJieStar = BrickController2.Windows.PlatformServices.DeviceManagement.JieStar.JieStarPlatformService;
using WinMK = BrickController2.Windows.PlatformServices.DeviceManagement.MouldKing.MKPlatformService;
using WinPowerBox = BrickController2.Windows.PlatformServices.DeviceManagement.PowerBox.PowerBoxPlatformService;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

/// <summary>
/// Verifies with the REAL WinUI platform services (compiled into this test project) and the independent offset-15
/// reference that the stick payload derived from the WinUI layout equals the layout the stick expects for every
/// vendor, documents the raw sizes (including the PowerBox 26 vs 18 byte difference) and pins golden payloads.
/// </summary>
public class StickPayloadNormalizerTests
{
    private static byte[] Telegram(int length) => Enumerable.Range(0, length).Select(i => (byte)(0x40 + i * 7)).ToArray();

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void MouldKing_WindowsLayoutNormalisesToOffset15Layout(int telegramLength)
    {
        var reference = Offset15Reference.MouldKing(Telegram(telegramLength));
        new WinMK().TryGetRfPayload(Telegram(telegramLength), out var windows);

        reference.Should().HaveCount(24);
        windows.Should().HaveCount(27);
        Normalize(MKProtocol.ManufacturerID, windows).Should().Equal(reference);
    }

    [Fact]
    public void JieStar_WindowsLayoutNormalisesToOffset15Layout()
    {
        var reference = Offset15Reference.JieStar(0x12, Telegram(8));
        new WinJieStar().TryGetRfPayload(0x12, Telegram(8), out var windows);

        reference.Should().HaveCount(24);
        windows.Should().HaveCount(27);
        Normalize(JieStarProtocol.ManufacturerID, windows).Should().Equal(reference);
    }

    [Fact]
    public void CaDAV1_WindowsLayoutNormalisesToOffset15Layout()
    {
        var reference = Offset15Reference.CaDAV1(Telegram(16));
        new WinCaDA().TryGetRfPayload(Telegram(16), out var windows);

        reference.Should().HaveCount(24, "3 header + 3 seed + 16 telegram + 2 checksum, no padding");
        windows.Should().HaveCount(27);
        Normalize(CaDAProtocol.ManufacturerID, windows).Should().Equal(reference);
    }

    [Fact]
    public void PowerBox_WindowsPayloadHas26BytesReference18_StickSendsTheOffset15Layout()
    {
        var reference = Offset15Reference.PowerBox(Telegram(8));
        new WinPowerBox().TryGetRfPayload(Telegram(8), out var windows);

        reference.Should().HaveCount(18, "3 header + 5 seed + 8 telegram + 2 checksum");
        windows.Should().HaveCount(26, "WinUI pads 23 + 3 offset bytes: 18 real bytes plus 5 filler bytes");

        // the first 18 bytes after the offset are the real data, identical to the reference
        windows.Skip(3).Take(18).Should().Equal(reference);
        Normalize(PowerBoxProtocol.ManufacturerID, windows).Should().Equal(reference);
    }

    [Fact]
    public void CaDAV2_UnencryptedSixteenBytes_PassThroughUnchanged()
    {
        byte[] v2 = Telegram(16);

        Normalize(CaDAProtocol.ManufacturerID, v2).Should().Equal(v2);
    }

    [Fact]
    public void Offset15Layouts_PassThroughUnchanged()
    {
        var mk = Offset15Reference.MouldKing(Telegram(10));

        Normalize(MKProtocol.ManufacturerID, mk).Should().Equal(mk);
    }

    [Fact]
    public void TooLongPayload_IsRejected()
    {
        StickPayloadNormalizer.TryNormalize(MKProtocol.ManufacturerID, new byte[40], out var data).Should().BeFalse();
        data.Should().BeNull();
    }

    private static byte[] Normalize(ushort manufacturerId, byte[] raw)
    {
        StickPayloadNormalizer.TryNormalize(manufacturerId, raw, out var data).Should().BeTrue();
        return data!;
    }
}
