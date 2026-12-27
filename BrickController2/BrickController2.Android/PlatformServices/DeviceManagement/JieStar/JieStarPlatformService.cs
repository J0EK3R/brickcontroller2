using BrickController2.DeviceManagement.JieStar;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;

namespace BrickController2.Droid.PlatformServices.DeviceManagement.JieStar;

public class JieStarPlatformService : IJieStarPlatformService
{
    // Android advertising sets are non-connectable, so the PDU carries no Flags field
    private const int HeaderOffset = AdvertisingHeaderOffset.WithoutFlags;
    private const int PayloadLength = 24;

    public bool TryGetRfPayload(byte ctxValue2, byte[] rawData, out byte[] rfPayload)
    {
        rfPayload = new byte[PayloadLength];
        int payloadLength = CryptTools.GetRfPayload(JieStarProtocol.SeedArray, JieStarProtocol.HeaderArray, rawData, HeaderOffset, JieStarProtocol.CTXValue1, ctxValue2, rfPayload);

        // fill rest of array
        for (int index = payloadLength; index < PayloadLength; index++)
        {
            rfPayload[index] = (byte)(index + 1);
        }

        return true;
    }
}
