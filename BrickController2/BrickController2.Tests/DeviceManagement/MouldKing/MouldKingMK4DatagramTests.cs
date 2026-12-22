using BrickController2.DeviceManagement.MouldKing;
using FluentAssertions;
using System;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

[Collection(typeof(MK4SharedTelegramCollection))]
public sealed class MouldKingMK4DatagramTests : MouldKingDatagramTestsBase
{
    private const byte PayloadIdentifierConnect1 = 0xad;
    private const byte PayloadIdentifierConnect2 = 0x52;
    private const byte PayloadIdentifierCommand1 = 0x7d;
    private const byte PayloadIdentifierCommand2 = 0x82;

    /// <summary>
    /// This test checks that the payload identifiers are correctly set in the connect datagram for each device address.
    /// </summary>
    /// <param name="deviceAddress">The address of the device to test.</param>
    [Theory]
    [InlineData(MK4.Device1)]
    [InlineData(MK4.Device2)]
    [InlineData(MK4.Device3)]
    public void TryGetTelegram_ConnectDatagram_PayloadIdentifier(string deviceAddress)
    {
        MK4 device = new MK4("MK4", deviceAddress, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(true, out byte[] payload).Should().BeTrue();
        payload[0].Should().Be(PayloadIdentifierConnect1);
        payload[7].Should().Be(PayloadIdentifierConnect2);
    }

    /// <summary>
    /// This test checks that the AppIdentifier is correctly included in the connect datagram payload for each device address.
    /// </summary>
    /// <param name="deviceAddress">The address of the device to test.</param>
    [Theory]
    [InlineData(MK4.Device1)]
    [InlineData(MK4.Device2)]
    [InlineData(MK4.Device3)]
    public void TryGetTelegram_ConnectDatagram_AppIdentifier(string deviceAddress)
    {
        MK4 device = new MK4("MK4", deviceAddress, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(true, out byte[] payload).Should().BeTrue();
        payload[1].Should().Be(AppIdentifier1);
        payload[2].Should().Be(AppIdentifier2);
    }

    /// <summary>
    /// This test checks that the payload identifiers are correctly set in the command datagram for each device address.
    /// </summary>
    /// <param name="deviceAddress">The address of the device to test.</param>
    [Theory]
    [InlineData(MK4.Device1)]
    [InlineData(MK4.Device2)]
    [InlineData(MK4.Device3)]
    public void TryGetTelegram_CommandDatagram_PayloadIdentifier(string deviceAddress)
    {
        MK4 device = new MK4("MK4", deviceAddress, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[0].Should().Be(PayloadIdentifierCommand1);
        payload[9].Should().Be(PayloadIdentifierCommand2);
    }

    /// <summary>
    /// This test checks that the AppIdentifier is correctly included in the command datagram payload for each device address.
    /// </summary>
    /// <param name="deviceAddress">The address of the device to test.</param>
    [Theory]
    [InlineData(MK4.Device1)]
    [InlineData(MK4.Device2)]
    [InlineData(MK4.Device3)]
    public void TryGetTelegram_CommandDatagram_AppIdentifier(string deviceAddress)
    {
        MK4 device = new MK4("MK4", deviceAddress, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[1].Should().Be(AppIdentifier1);
        payload[2].Should().Be(AppIdentifier2);
    }

    /// <summary>
    /// This test checks that the command datagram payload is correctly constructed based on the set output values for each device address.
    /// </summary>
    /// <param name="deviceAddress">The address of the device to test.</param>
    /// <param name="setValues">The set values for each channel.</param>
    /// <param name="expectedPayload">The expected payload for the command datagram.</param>
    [Theory]
    [InlineData(MK4.Device1, new float[] { 0.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x88, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]      // all channels neutral
    [InlineData(MK4.Device1, new float[] { 1.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0xf8, 0x88, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]      // channel 1 maximum, others neutral
    [InlineData(MK4.Device1, new float[] { 0.0f, 1.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x8f, 0x88, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]      // channel 2 maximum, others neutral
    [InlineData(MK4.Device1, new float[] { 0.0f, 0.0f, 1.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0xf8, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]      // channel 3 maximum, others neutral
    [InlineData(MK4.Device1, new float[] { 0.0f, 0.0f, 0.0f, 1.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x8f, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]      // channel 4 maximum, others neutral
    [InlineData(MK4.Device1, new float[] { -1.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x78, 0x88, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]     // channel 1 minimum, others neutral
    [InlineData(MK4.Device1, new float[] { 0.0f, -1.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x87, 0x88, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]     // channel 2 minimum, others neutral
    [InlineData(MK4.Device1, new float[] { 0.0f, 0.0f, -1.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x78, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]     // channel 3 minimum, others neutral
    [InlineData(MK4.Device1, new float[] { 0.0f, 0.0f, 0.0f, -1.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x87, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]     // channel 4 minimum, others neutral
    [InlineData(MK4.Device1, new float[] { 9.0f, 9.0f, 9.0f, 9.0f, }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0xff, 0xff, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]     // all channels above maximum, should be clamped to maximum
    [InlineData(MK4.Device1, new float[] { -9.0f, -9.0f, -9.0f, -9.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x77, 0x77, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]  // all channels below minimum, should be clamped to minimum

    [InlineData(MK4.Device2, new float[] { 0.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x88, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]      // all channels neutral
    [InlineData(MK4.Device2, new float[] { 9.0f, 9.0f, 9.0f, 9.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x88, 0xff, 0xff, 0x88, 0x88, PayloadIdentifierCommand2 })]      // all channels above maximum, should be clamped to maximum
    [InlineData(MK4.Device2, new float[] { -9.0f, -9.0f, -9.0f, -9.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x88, 0x77, 0x77, 0x88, 0x88, PayloadIdentifierCommand2 })]  // all channels below minimum, should be clamped to minimum

    [InlineData(MK4.Device3, new float[] { 0.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x88, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2 })]      // all channels neutral
    [InlineData(MK4.Device3, new float[] { 9.0f, 9.0f, 9.0f, 9.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x88, 0x88, 0x88, 0xff, 0xff, PayloadIdentifierCommand2 })]      // all channels above maximum, should be clamped to maximum
    [InlineData(MK4.Device3, new float[] { -9.0f, -9.0f, -9.0f, -9.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x88, 0x88, 0x88, 0x88, 0x77, 0x77, PayloadIdentifierCommand2 })]  // all channels below minimum, should be clamped to minimum
    public void TryGetTelegram_CommandDatagram_Payload(string deviceAddress, float[] setValues, byte[] expectedPayload)
    {
        MK4 device = new MK4("MK4", deviceAddress, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        // Set the output values for the device
        for (int i = 0; i < setValues.Length; i++)
        {
            device.SetOutput(i, setValues[i]);
        }

        // Get the command datagram payload
        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();

        // Check that the payload matches the expected values
        payload.Should().BeEquivalentTo(expectedPayload);
    }

    /// <summary>
    /// Tests that setting an illegal channel index throws an ArgumentOutOfRangeException.
    /// </summary>
    /// <param name="deviceAddress">The address of the device to test.</param>
    [Theory]
    [InlineData(MK4.Device1)]
    [InlineData(MK4.Device2)]
    [InlineData(MK4.Device3)]
    public void TryGetTelegram_CommandDatagram_SetIllegalChannel(string deviceAddress)
    {
        MK4 device = new MK4("MK4", deviceAddress, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        Action action = () => device.SetOutput(device.NumberOfChannels, 0);

        action.Should().Throw<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// This test checks that the command datagram payload is correctly constructed based on the set output values for multiple devices, ensuring that each device's payload is independent of the others.
    /// </summary>
    [Fact]
    public void TryGetTelegram_CommandDatagram_InstanceInteraction()
    {
        // Attention! - the MK4 devices static base telegram is interacted by all instances!

        float[] setValues1 = [1.0f, 1.0f, 1.0f, 1.0f];
        byte[] expectedPayload1 = [PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0xff, 0xff, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2];

        float[] setValues2 = [0.0f, 0.0f, 0.0f, 0.0f];
        byte[] expectedPayload2 = [PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0xff, 0xff, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2];

        float[] setValues3 = [0.0f, 0.0f, 0.0f, 0.0f];
        byte[] expectedPayload3 = [PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0xff, 0xff, 0x88, 0x88, 0x88, 0x88, PayloadIdentifierCommand2];

        MK4 device1 = new MK4("MK4", MK4.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        MK4 device2 = new MK4("MK4", MK4.Device2, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        MK4 device3 = new MK4("MK4", MK4.Device3, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        // Set the output values for the device
        for (int i = 0; i < setValues1.Length; i++)
        {
            device1.SetOutput(i, setValues1[i]);
            device2.SetOutput(i, setValues2[i]);
            device3.SetOutput(i, setValues3[i]);
        }

        // Get the command datagram payload
        device1.TryGetTelegram(false, out byte[] payload1).Should().BeTrue();
        device2.TryGetTelegram(false, out byte[] payload2).Should().BeTrue();
        device3.TryGetTelegram(false, out byte[] payload3).Should().BeTrue();

        // Check that the payload matches the expected values
        payload1.Should().BeEquivalentTo(expectedPayload1);
        payload2.Should().BeEquivalentTo(expectedPayload2);
        payload3.Should().BeEquivalentTo(expectedPayload3);
    }

    /// <summary>
    /// The telegram of the first instance (the one the shared handler asks) shows the values of all three instances.
    /// </summary>
    [Fact]
    public void TryGetTelegram_ValuesOfOtherInstances_VisibleInFirstInstance()
    {
        MK4 device1 = new MK4("MK4", MK4.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        MK4 device2 = new MK4("MK4", MK4.Device2, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        MK4 device3 = new MK4("MK4", MK4.Device3, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device2.SetOutput(0, 1.0f);
        device3.SetOutput(3, -1.0f);

        device1.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3..9].Should().Equal(0x88, 0x88, 0xf8, 0x88, 0x88, 0x87);
    }

    /// <summary>
    /// A fresh instance resets the nibbles of all instances to neutral, a later identical output counts as a change and is sent again.
    /// </summary>
    [Fact]
    public void SetChannelOutput_AfterOtherInstanceInit_ChangesAgain()
    {
        MK4 device1 = new MK4("MK4", MK4.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device1.SetOutput(0, 1.0f);
        device1.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3].Should().Be(0xf8);

        MK4 device2 = new MK4("MK4", MK4.Device2, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device2.TryGetTelegram(false, out payload).Should().BeTrue();
        payload[3..9].Should().OnlyContain(b => b == 0x88);

        device1.SetChannelOutput(0, 1.0f).Should().BeTrue();
        device1.TryGetTelegram(false, out payload).Should().BeTrue();
        payload[3].Should().Be(0xf8);
    }

    /// <summary>
    /// Setting the same value again is not a change.
    /// </summary>
    [Fact]
    public void SetChannelOutput_SameValueTwice_SecondIsNoChange()
    {
        MK4 device = new MK4("MK4", MK4.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.SetChannelOutput(1, 1.0f).Should().BeTrue();
        device.SetChannelOutput(1, 1.0f).Should().BeFalse();
    }

    /// <summary>
    /// A fresh device sends the neutral nibble 0x8 on all channels (the group default of 0 must not leak).
    /// </summary>
    [Fact]
    public void TryGetTelegram_FreshDevice_AllChannelsNeutral()
    {
        MK4 device = new MK4("MK4", MK4.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3..9].Should().OnlyContain(b => b == 0x88);
    }

    /// <summary>
    /// Repeated calls without a change keep returning true with the same payload.
    /// </summary>
    [Fact]
    public void TryGetTelegram_RepeatedCalls_SamePayload()
    {
        MK4 device = new MK4("MK4", MK4.Device1, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device.SetOutput(2, 1.0f);

        for (int i = 0; i < 10; i++)
        {
            device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
            payload[3..9].Should().Equal(0x88, 0xf8, 0x88, 0x88, 0x88, 0x88);
        }
    }
}
