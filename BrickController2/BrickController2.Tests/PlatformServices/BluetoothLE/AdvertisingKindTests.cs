// Tests of the rule that decides which kind of advertising set a telegram needs.

using System;
using BrickController2.DeviceManagement.CaDA;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;
using AndroidCaDA = BrickController2.Droid.PlatformServices.DeviceManagement.CaDA.CaDAPlatformService;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// <see cref="AdvertisingKinds.Of"/>: only the plain 16 byte CaDA Rev2 telegram needs a connectable set.
/// </summary>
public class AdvertisingKindTests
{
    [Theory]
    [InlineData(0xC200, 16, AdvertisingKind.Connectable)]      // CaDA Rev2
    [InlineData(0xC200, 24, AdvertisingKind.NonConnectable)]   // scrambled CaDA
    [InlineData(0xC200, 18, AdvertisingKind.NonConnectable)]
    [InlineData(0xFFF0, 24, AdvertisingKind.NonConnectable)]   // MouldKing / JieStar
    [InlineData(0xFFF0, 16, AdvertisingKind.NonConnectable)]   // the manufacturer id alone decides nothing, nor does the length alone
    [InlineData(0xFF00, 18, AdvertisingKind.NonConnectable)]   // PowerBox
    [InlineData(0xFFF0, 0, AdvertisingKind.NonConnectable)]
    [InlineData(0xFFF0, 1, AdvertisingKind.NonConnectable)]    // payloads of the shaper tests
    [InlineData(0xFFF0, 2, AdvertisingKind.NonConnectable)]
    public void Of_ClassifiesByManufacturerIdAndLength(int manufacturerId, int length, AdvertisingKind expected)
    {
        AdvertisingKinds.Of((ushort)manufacturerId, new byte[length]).Should().Be(expected);
    }

    /// <summary>
    /// Guards the coupling to the real encoders: the CaDA Rev2 encoder (through the platform service of Android) must
    /// produce a telegram that is classified as connectable, the scrambled encoder must not.
    /// </summary>
    [Fact]
    public void Of_RealCaDAEncoders_Rev2IsConnectableAndScrambledIsNot()
    {
        Mock<ICaDADeviceManager> manager = new();
        manager.Setup(x => x.GetAppId()).Returns(new byte[] { 0x13, 0x57, 0x9B });
        MessageEncoderFactory factory = new(manager.Object, new AndroidCaDA(), new Random(1));
        Half[] values = [(Half)0, (Half)0, (Half)0, (Half)0];

        byte[] rev2Telegram = factory.Create(new byte[16]).Encode(values);
        byte[] scrambledTelegram = factory.Create(new byte[18]).Encode(values);

        AdvertisingKinds.Of(BrickController2.Protocols.CaDAProtocol.ManufacturerID, rev2Telegram).Should().Be(AdvertisingKind.Connectable);
        AdvertisingKinds.Of(BrickController2.Protocols.CaDAProtocol.ManufacturerID, scrambledTelegram).Should().Be(AdvertisingKind.NonConnectable);
    }
}
