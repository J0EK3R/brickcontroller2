// Reference for the stick payload layout: manufacturer data whitened for PDU byte offset 15, because the USB stick
// sends the AD flags field in front of the manufacturer data. Built only from the shared CryptTools and the protocol
// constants, so the stick tests do not depend on the Android platform services (which may use a different offset).
using BrickController2.DeviceManagement.CaDA;
using BrickController2.DeviceManagement.JieStar;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.DeviceManagement.PowerBox;
using BrickController2.Protocols;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

/// <summary>
/// Computes the payloads the stick expects (whitening offset 15) from the shared crypto and protocol constants.
/// </summary>
internal static class Offset15Reference
{
    /// <summary>
    /// PDU byte the whitening starts at (flags field of the stick included).
    /// </summary>
    private const int HeaderOffset = 15;

    /// <summary>
    /// Payload length of MouldKing, JieStar and CaDA V1 (the CaDA V1 payload has no filler).
    /// </summary>
    private const int FullLength = 24;

    /// <summary>
    /// Payload length of PowerBox (3 header + 5 seed + 8 telegram + 2 checksum).
    /// </summary>
    private const int PowerBoxLength = 18;

    /// <summary>
    /// MouldKing payload: 24 bytes, unused tail filled with <c>(byte)(index + 1)</c>.
    /// </summary>
    public static byte[] MouldKing(byte[] telegram) =>
        WithFiller(MKProtocol.SeedArray, MKProtocol.HeaderArray, telegram, MKProtocol.CTXValue1, MKProtocol.CTXValue2, FullLength);

    /// <summary>
    /// JieStar payload: 24 bytes, unused tail filled with <c>(byte)(index + 1)</c>.
    /// </summary>
    public static byte[] JieStar(byte ctxValue2, byte[] telegram) =>
        WithFiller(JieStarProtocol.SeedArray, JieStarProtocol.HeaderArray, telegram, JieStarProtocol.CTXValue1, ctxValue2, FullLength);

    /// <summary>
    /// PowerBox payload: 18 bytes.
    /// </summary>
    public static byte[] PowerBox(byte[] telegram) =>
        WithFiller(PowerBoxProtocol.SeedArray, PowerBoxProtocol.HeaderArray, telegram, PowerBoxProtocol.CTXValue1, PowerBoxProtocol.CTXValue2, PowerBoxLength);

    /// <summary>
    /// CaDA V1 payload: 24 bytes, filled completely by the cipher (3 header + 3 seed + 16 telegram + 2 checksum).
    /// </summary>
    public static byte[] CaDAV1(byte[] telegram)
    {
        var payload = new byte[FullLength];
        CryptTools.GetRfPayload(CaDAProtocol.SeedArray, CaDAProtocol.HeaderArray, telegram, HeaderOffset, CaDAProtocol.CTXValue1, CaDAProtocol.CTXValue2, payload);
        return payload;
    }

    /// <summary>
    /// Encrypts the telegram and fills the rest of the payload with <c>(byte)(index + 1)</c>.
    /// </summary>
    private static byte[] WithFiller(byte[] seed, byte[] header, byte[] telegram, byte ctx1, byte ctx2, int length)
    {
        var payload = new byte[length];
        int used = CryptTools.GetRfPayload(seed, header, telegram, HeaderOffset, ctx1, ctx2, payload);
        for (int index = used; index < length; index++)
        {
            payload[index] = (byte)(index + 1);
        }

        return payload;
    }
}
