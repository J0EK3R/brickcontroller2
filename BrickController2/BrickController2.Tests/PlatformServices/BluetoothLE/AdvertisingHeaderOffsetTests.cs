// Tests of the header offset rule and of the payloads generated for sets without a Flags field (offset 12).

using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using FluentAssertions;
using Xunit;
using AndroidCaDA = BrickController2.Droid.PlatformServices.DeviceManagement.CaDA.CaDAPlatformService;
using AndroidJieStar = BrickController2.Droid.PlatformServices.DeviceManagement.JieStar.JieStarPlatformService;
using AndroidMK = BrickController2.Droid.PlatformServices.DeviceManagement.MouldKing.MKPlatformService;
using AndroidPowerBox = BrickController2.Droid.PlatformServices.DeviceManagement.PowerBox.PowerBoxPlatformService;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// Android puts a Flags field in front of the manufacturer data of connectable sets only, so the payload of the
/// advertising devices has to be generated for position 15 (connectable) or 12 (scannable, nonconnectable).
/// </summary>
public class AdvertisingHeaderOffsetTests
{
    /// <summary>Total length of the payloads of the platform services (the encoded part is followed by padding).</summary>
    private const int PayloadLength = 24;

    [Theory]
    [InlineData(AdvertisingSetType.Connectable, 15)]
    [InlineData(AdvertisingSetType.Scannable, 12)]
    [InlineData(AdvertisingSetType.NonConnectable, 12)]
    public void For_ReturnsTheOffsetOfTheSetType(AdvertisingSetType type, int expected)
    {
        AdvertisingHeaderOffset.For(type).Should().Be(expected);
    }

    /// <summary>
    /// Telegrams recorded from the app (offset 15, manufacturer id 0xFFF0) with the raw telegram they were generated from
    /// and the payload expected at offset 12. The expectation was calculated independently with the XOR rule of
    /// <see cref="ExpectedPayloadWithoutFlags"/>.
    /// </summary>
    [Theory]
    [InlineData("A4BE26000000005B", 18, "6DB643CF7E8F471141A3D8B851FA2AEFBE90131415161718", "18875287E8F8BFF2074A7368CFA919370408131415161718")] // SCM8 connect
    [InlineData("41BE26C0000000BF", 18, "6DB643CF7E8F4711A4A3D87851FA2A0B61F5131415161718", "18875287E8F8BFF2E24A73A8CFA919D3DB6D131415161718")] // SCM8 command
    [InlineData("6DBE268080808092", 18, "6DB643CF7E8F471188A3D838D17AAA2678EE131415161718", "18875287E8F8BFF2CE4A73E84F2999FEC276131415161718")] // MK6 connect
    [InlineData("61BE26CC80808080809E", 20, "6DB643CF7E8F471184A3D874D17AAA34674A38D315161718", "18875287E8F8BFF2C24A73A44F2999ECDDD230F715161718")] // MK6 command
    public void GetRfPayload_RecordedTelegrams_MatchTheGoldenValuesAtBothOffsets(string rawHex, int encodedLength, string expected15Hex, string expected12Hex)
    {
        byte[] raw = Convert.FromHexString(rawHex);

        byte[] at15 = Generate(MKProtocol.SeedArray, MKProtocol.HeaderArray, MKProtocol.CTXValue1, MKProtocol.CTXValue2, raw, AdvertisingHeaderOffset.For(AdvertisingSetType.Connectable));
        byte[] at12 = Generate(MKProtocol.SeedArray, MKProtocol.HeaderArray, MKProtocol.CTXValue1, MKProtocol.CTXValue2, raw, AdvertisingHeaderOffset.For(AdvertisingSetType.NonConnectable));

        Convert.ToHexString(at15).Should().Be(expected15Hex);
        Convert.ToHexString(at12).Should().Be(expected12Hex);
        // the golden values themselves follow the XOR rule
        ExpectedPayloadWithoutFlags(Convert.FromHexString(expected15Hex), encodedLength, MKProtocol.CTXValue2).Should().Equal(Convert.FromHexString(expected12Hex));
    }

    /// <summary>
    /// All four protocols: the payload at offset 12 equals the payload at offset 15 converted with the XOR rule.
    /// </summary>
    [Theory]
    [MemberData(nameof(Protocols))]
    public void GetRfPayload_AllProtocols_Offset12FollowsTheXorRule(string name, byte[] seed, byte[] header, byte ctx1, byte ctx2, byte[] raw)
    {
        byte[] at15 = Generate(seed, header, ctx1, ctx2, raw, 15);
        byte[] at12 = Generate(seed, header, ctx1, ctx2, raw, 12);
        int encodedLength = header.Length + seed.Length + raw.Length + 2;

        at12.Should().NotEqual(at15, name);
        at12.Should().Equal(ExpectedPayloadWithoutFlags(at15, encodedLength, ctx2), name);
    }

    /// <summary>
    /// The real Android platform services read the advertising type live: a runtime change of the type changes the
    /// header offset of the next payload, a change back restores the payload of the connectable sets.
    /// </summary>
    [Fact]
    public void AndroidPlatformServices_FollowTheAdvertisingTypeOfTheOptions()
    {
        AdvertisingShaperOptions options = new();
        byte[] raw = CaDARaw;
        byte[] mkRaw = MkRaw;
        (string Name, Func<byte[]> Make, byte[] Seed, byte[] Header, byte Ctx1, byte Ctx2, byte[] Raw)[] cases =
        [
            ("MouldKing", () => Call(new AndroidMK(options), mkRaw), MKProtocol.SeedArray, MKProtocol.HeaderArray, MKProtocol.CTXValue1, MKProtocol.CTXValue2, mkRaw),
            ("JieStar", () => Call(new AndroidJieStar(options), JieStarProtocol.CTXValue2, mkRaw), JieStarProtocol.SeedArray, JieStarProtocol.HeaderArray, JieStarProtocol.CTXValue1, JieStarProtocol.CTXValue2, mkRaw),
            ("CaDA", () => Call(new AndroidCaDA(options), raw), CaDAProtocol.SeedArray, CaDAProtocol.HeaderArray, CaDAProtocol.CTXValue1, CaDAProtocol.CTXValue2, raw),
            ("PowerBox", () => Call(new AndroidPowerBox(options), mkRaw), PowerBoxProtocol.SeedArray, PowerBoxProtocol.HeaderArray, PowerBoxProtocol.CTXValue1, PowerBoxProtocol.CTXValue2, mkRaw),
        ];

        foreach (var c in cases)
        {
            options.AdvertisingType = AdvertisingSetType.Connectable;
            byte[] connectable = c.Make();
            options.AdvertisingType = AdvertisingSetType.NonConnectable;
            byte[] nonConnectable = c.Make();
            options.AdvertisingType = AdvertisingSetType.Scannable;
            byte[] scannable = c.Make();
            options.AdvertisingType = AdvertisingSetType.Connectable;
            byte[] again = c.Make();

            // compare the encoded part (the platform services differ in the padding they add)
            int encoded = c.Header.Length + c.Seed.Length + c.Raw.Length + 2;
            connectable.Take(encoded).Should().Equal(Generate(c.Seed, c.Header, c.Ctx1, c.Ctx2, c.Raw, 15).Take(encoded), c.Name);
            nonConnectable.Take(encoded).Should().Equal(Generate(c.Seed, c.Header, c.Ctx1, c.Ctx2, c.Raw, 12).Take(encoded), c.Name);
            scannable.Should().Equal(nonConnectable, c.Name);
            again.Should().Equal(connectable, c.Name);
            connectable.Should().NotEqual(nonConnectable, c.Name);
        }
    }

    private static byte[] Call(AndroidMK service, byte[] raw) { service.TryGetRfPayload(raw, out var payload); return payload; }

    private static byte[] Call(AndroidJieStar service, byte ctx2, byte[] raw) { service.TryGetRfPayload(ctx2, raw, out var payload); return payload; }

    private static byte[] Call(AndroidCaDA service, byte[] raw) { service.TryGetRfPayload(raw, out var payload); return payload; }

    private static byte[] Call(AndroidPowerBox service, byte[] raw) { service.TryGetRfPayload(raw, out var payload); return payload; }

    /// <summary>Raw telegram of the MouldKing, JieStar and PowerBox devices (8 bytes).</summary>
    private static readonly byte[] MkRaw = [0xAD, 0x7B, 0xA7, 0x80, 0x80, 0x80, 0x4F, 0x52];

    /// <summary>Raw telegram of the CaDA devices (16 bytes, fills the 24 byte payload).</summary>
    private static readonly byte[] CaDARaw = [0x75, 0x13, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80, 0x80, 0x00, 0x00, 0x00, 0x00];

    public static IEnumerable<object[]> Protocols() =>
    [
        ["MouldKing", MKProtocol.SeedArray, MKProtocol.HeaderArray, MKProtocol.CTXValue1, MKProtocol.CTXValue2, MkRaw],
        ["JieStar", JieStarProtocol.SeedArray, JieStarProtocol.HeaderArray, JieStarProtocol.CTXValue1, JieStarProtocol.CTXValue2, MkRaw],
        ["CaDA", CaDAProtocol.SeedArray, CaDAProtocol.HeaderArray, CaDAProtocol.CTXValue1, CaDAProtocol.CTXValue2, CaDARaw],
        ["PowerBox", PowerBoxProtocol.SeedArray, PowerBoxProtocol.HeaderArray, PowerBoxProtocol.CTXValue1, PowerBoxProtocol.CTXValue2, MkRaw],
    ];

    /// <summary>
    /// Generates a payload like the platform services do: encoded part followed by the padding (index + 1).
    /// </summary>
    private static byte[] Generate(byte[] seed, byte[] header, byte ctx1, byte ctx2, byte[] raw, int headerOffset)
    {
        byte[] payload = new byte[PayloadLength];
        int length = CryptTools.GetRfPayload(seed, header, raw, headerOffset, ctx1, ctx2, payload);
        for (int index = length; index < PayloadLength; index++)
        {
            payload[index] = (byte)(index + 1);
        }

        return payload;
    }

    /// <summary>
    /// The expectation, written independently of <see cref="CryptTools"/>: the whitening of the packet is a XOR with a
    /// byte stream that starts at the first byte of the PDU, so a payload that moves from byte 15 to byte 12 changes by
    /// W[15+i] xor W[12+i] (W = whitening stream of the context value). The padding is not whitened.
    /// </summary>
    private static byte[] ExpectedPayloadWithoutFlags(byte[] payloadAt15, int encodedLength, byte ctxValue2)
    {
        byte[] stream = WhiteningStream(ctxValue2, 15 + PayloadLength);
        byte[] result = (byte[])payloadAt15.Clone();
        for (int i = 0; i < encodedLength; i++)
        {
            result[i] = (byte)(payloadAt15[i] ^ stream[15 + i] ^ stream[12 + i]);
        }

        return result;
    }

    /// <summary>
    /// BLE whitening stream (7 bit LFSR, polynomial x^7 + x^4 + 1, least significant bit first) of the given context value.
    /// </summary>
    private static byte[] WhiteningStream(byte ctxValue, int length)
    {
        // state bits: position 0 is always 1, positions 1..6 are bits 5..0 of the context value
        int state = 1;
        for (int bit = 5; bit >= 0; bit--)
        {
            state = (state << 1) | ((ctxValue >> bit) & 1);
        }

        // state now holds position 0 in bit 6 ... position 6 in bit 0
        int[] reg = new int[7];
        for (int p = 0; p < 7; p++)
        {
            reg[p] = (state >> (6 - p)) & 1;
        }

        byte[] stream = new byte[length];
        for (int i = 0; i < length; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                int feedback = reg[3] ^ reg[6];
                // shift: positions move up by one, position 0 takes the old position 6, position 4 gets the feedback
                int last = reg[6];
                reg[6] = reg[5];
                reg[5] = reg[4];
                reg[4] = feedback;
                reg[3] = reg[2];
                reg[2] = reg[1];
                reg[1] = reg[0];
                reg[0] = last;
                stream[i] |= (byte)(reg[0] << bit);
            }
        }

        return stream;
    }
}
