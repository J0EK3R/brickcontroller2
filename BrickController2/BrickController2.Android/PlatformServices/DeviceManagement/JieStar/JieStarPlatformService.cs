using BrickController2.DeviceManagement.JieStar;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;

namespace BrickController2.Droid.PlatformServices.DeviceManagement.JieStar;

public class JieStarPlatformService : IJieStarPlatformService
{
    private const int PayloadLength = 24;

    /// <summary>
    /// Advertising settings of the phone; their type decides the header offset of every telegram.
    /// </summary>
    private readonly AdvertisingShaperOptions _shaperOptions;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="shaperOptions">the live advertising settings (type of the advertising sets)</param>
    public JieStarPlatformService(AdvertisingShaperOptions shaperOptions)
    {
        _shaperOptions = shaperOptions;
    }

    public bool TryGetRfPayload(byte ctxValue2, byte[] rawData, out byte[] rfPayload)
    {
        rfPayload = new byte[PayloadLength];
        int payloadLength = CryptTools.GetRfPayload(JieStarProtocol.SeedArray, JieStarProtocol.HeaderArray, rawData, AdvertisingHeaderOffset.For(_shaperOptions.AdvertisingType), JieStarProtocol.CTXValue1, ctxValue2, rfPayload);

        // fill rest of array
        for (int index = payloadLength; index < PayloadLength; index++)
        {
            rfPayload[index] = (byte)(index + 1);
        }

        return true;
    }
}
