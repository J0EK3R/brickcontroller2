// Golden payloads for the offset-15 reference of the USB stick tests. The hex strings were recorded from the Android
// platform services while they still used whitening offset 15 (before the shaper block changed Android to offset 12).
using System;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

/// <summary>
/// Pins <see cref="Offset15Reference"/> to payloads recorded from the former Android services, so that the reference
/// itself cannot drift unnoticed.
/// </summary>
public class Offset15ReferenceTests
{
    /// <summary>
    /// Deterministic telegram: byte i is 0x40 + 7 * i.
    /// </summary>
    private static byte[] Telegram(int length) => Enumerable.Range(0, length).Select(i => (byte)(0x40 + i * 7)).ToArray();

    [Fact]
    public void MouldKing_8ByteTelegram_MatchesRecordedPayload() =>
        Convert.ToHexString(Offset15Reference.MouldKing(Telegram(8))).Should().Be("6DB643CF7E8F4711A55AB0ED0D9940C54203131415161718");

    [Fact]
    public void MouldKing_10ByteTelegram_MatchesRecordedPayload() =>
        Convert.ToHexString(Offset15Reference.MouldKing(Telegram(10))).Should().Be("6DB643CF7E8F4711A55AB0ED0D9940C59FAB4A7F15161718");

    [Fact]
    public void MouldKing_ZeroTelegrams_MatchRecordedPayloads()
    {
        Convert.ToHexString(Offset15Reference.MouldKing(new byte[8])).Should().Be("6DB643CF7E8F4711E51DFEB851FA2AB4C85C131415161718");
        Convert.ToHexString(Offset15Reference.MouldKing(new byte[10])).Should().Be("6DB643CF7E8F4711E51DFEB851FA2AB4E7D4F01115161718");
    }

    [Fact]
    public void JieStar_Context0x12_MatchesRecordedPayload() =>
        Convert.ToHexString(Offset15Reference.JieStar(0x12, Telegram(8))).Should().Be("D95197C3C8A161136CA8BE92D1B13DD09870131415161718");

    [Fact]
    public void CaDAV1_16ByteTelegram_MatchesRecordedPayload() =>
        Convert.ToHexString(Offset15Reference.CaDAV1(Telegram(16))).Should().Be("EE1BC8AF9F3CF816B47FE884BE7DCE51A08F5D69ACD66054");

    [Fact]
    public void PowerBox_8ByteTelegram_MatchesRecordedPayload() =>
        Convert.ToHexString(Offset15Reference.PowerBox(Telegram(8))).Should().Be("6DB643CF7E8F4711A55AB0ED0D9940C54203");
}
