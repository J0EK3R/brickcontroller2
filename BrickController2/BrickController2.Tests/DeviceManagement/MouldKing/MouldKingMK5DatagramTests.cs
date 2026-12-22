using BrickController2.DeviceManagement.MouldKing;
using FluentAssertions;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

public sealed class MouldKingMK5DatagramTests : MouldKingDatagramTestsBase
{
    private const byte PayloadIdentifierConnect1 = 0xad;
    private const byte PayloadIdentifierConnect2 = 0x52;
    private const byte PayloadIdentifierCommand1 = 0x7d;
    private const byte PayloadIdentifierCommand2 = 0x82;

    /// <summary>
    /// This test checks that the payload identifiers are correctly set in the connect datagram for each device address.
    /// </summary>
    [Fact]
    public void TryGetTelegram_ConnectDatagram_PayloadIdentifier()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(true, out byte[] payload).Should().BeTrue();
        payload[0].Should().Be(PayloadIdentifierConnect1);
        payload[7].Should().Be(PayloadIdentifierConnect2);
    }

    /// <summary>
    /// This test checks that the AppIdentifier is correctly included in the connect datagram payload for each device address.
    /// </summary>
    [Fact]
    public void TryGetTelegram_ConnectDatagram_AppIdentifier()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(true, out byte[] payload).Should().BeTrue();
        payload[1].Should().Be(AppIdentifier1);
        payload[2].Should().Be(AppIdentifier2);
    }

    /// <summary>
    /// This test checks that the payload identifiers are correctly set in the command datagram for each device address.
    /// </summary>
    [Fact]
    public void TryGetTelegram_CommandDatagram_PayloadIdentifier()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[0].Should().Be(PayloadIdentifierCommand1);
        payload[9].Should().Be(PayloadIdentifierCommand2);
    }

    /// <summary>
    /// This test checks that the AppIdentifier is correctly included in the command datagram payload for each device address.
    /// </summary>
    [Fact]
    public void TryGetTelegram_CommandDatagram_AppIdentifier()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[1].Should().Be(AppIdentifier1);
        payload[2].Should().Be(AppIdentifier2);
    }

    /// <summary>
    /// This test checks that the command datagram payload is correctly constructed based on the set output values for each device address.
    /// </summary>
    /// <param name="setValues">The set values for each channel.</param>
    /// <param name="expectedPayload">The expected payload for the command datagram.</param>
    [Theory]
    [InlineData(new float[] { 0.0f, 0.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x00, 0x00, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]        // all channels neutral
    [InlineData(new float[] { 1.0f, 0.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0xf0, 0x00, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]        // channel 1 maximum, others neutral
    [InlineData(new float[] { 0.0f, 1.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x07, 0x00, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]        // channel 2 maximum, others neutral
    [InlineData(new float[] { 0.0f, 0.0f, 1.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x00, 0xf0, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]        // channel 3 maximum, others neutral
    [InlineData(new float[] { 0.0f, 0.0f, 0.0f, 1.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x00, 0x0f, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]        // channel 4 maximum, others neutral
    [InlineData(new float[] { 0.0f, 0.0f, 0.0f, 0.0f, 1.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x02, 0x00, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]        // channel 5 maximum, others neutral
    [InlineData(new float[] { -1.0f, 0.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x70, 0x00, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]       // channel 1 minimum, others neutral
    [InlineData(new float[] { 0.0f, -1.0f, 0.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x0f, 0x00, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]       // channel 2 minimum, others neutral
    [InlineData(new float[] { 0.0f, 0.0f, -1.0f, 0.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x00, 0xf0, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]       // channel 3 minimum, others neutral
    [InlineData(new float[] { 0.0f, 0.0f, 0.0f, -1.0f, 0.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x00, 0x07, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]       // channel 4 minimum, others neutral
    [InlineData(new float[] { 0.0f, 0.0f, 0.0f, 0.0f, -1.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x02, 0x00, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]       // channel 5 minimum, others neutral
    [InlineData(new float[] { 9.0f, 9.0f, 9.0f, 9.0f, 9.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0xf7, 0xff, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]        // all channels above maximum, should be clamped to maximum
    [InlineData(new float[] { -9.0f, -9.0f, -9.0f, -9.0f, -9.0f }, new byte[] { PayloadIdentifierCommand1, AppIdentifier1, AppIdentifier2, 0x7f, 0xf7, 0x80, 0x80, 0x80, 0x80, PayloadIdentifierCommand2 })]  // all channels below minimum, should be clamped to minimum
    public void TryGetTelegram_CommandDatagram_Payload(float[] setValues, byte[] expectedPayload)
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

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
    [Fact]
    public void TryGetTelegram_CommandDatagram_SetIllegalChannel()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        Action action = () => device.SetOutput(device.NumberOfChannels, 0);

        action.Should().Throw<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// A fresh device sends all channels neutral and the turret unlocked.
    /// </summary>
    [Fact]
    public void TryGetTelegram_FreshDevice_AllChannelsNeutral()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3..5].Should().Equal(0x00, 0x00);
    }

    /// <summary>
    /// With a neutral turret the lock changes the turret nibble from 0 to 2 and back, and notifies both times.
    /// </summary>
    [Fact]
    public void SetChannelOutput_LockWithNeutralTurret_ChangesNibble()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.SetChannelOutput(4, 1.0f).Should().BeTrue();
        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3].Should().Be(0x02);

        device.SetChannelOutput(4, 0.0f).Should().BeTrue();
        device.TryGetTelegram(false, out payload).Should().BeTrue();
        payload[3].Should().Be(0x00);
    }

    /// <summary>
    /// With a moving turret the lock does not change the telegram and does not notify.
    /// </summary>
    [Fact]
    public void SetChannelOutput_LockWithMovingTurret_NoChange()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device.SetOutput(1, 1.0f);

        device.SetChannelOutput(4, 1.0f).Should().BeFalse();
        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3].Should().Be(0x07);
    }

    /// <summary>
    /// A turret motion with nibble 2 equals the lock nibble: neither the lock change nor the motion
    /// change the telegram in the other state, so there is no notification.
    /// </summary>
    [Fact]
    public void SetChannelOutput_TurretMotionWithLockNibble_NoChangeWhileLocked()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device.SetOutput(4, 1.0f);

        // the turret value is inverted: 0.29 maps to the nibble 2
        device.SetChannelOutput(1, 0.29f).Should().BeFalse();
        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3].Should().Be(0x02);

        device.SetChannelOutput(1, 0.0f).Should().BeFalse();
        device.TryGetTelegram(false, out payload).Should().BeTrue();
        payload[3].Should().Be(0x02);
    }

    /// <summary>
    /// A turret motion with nibble 2 without lock differs from neutral and is a change.
    /// </summary>
    [Fact]
    public void SetChannelOutput_TurretMotionWithLockNibble_ChangesWhileUnlocked()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);

        device.SetChannelOutput(1, 0.29f).Should().BeTrue();
        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3].Should().Be(0x02);

        device.SetChannelOutput(1, 0.0f).Should().BeTrue();
        device.TryGetTelegram(false, out payload).Should().BeTrue();
        payload[3].Should().Be(0x00);
    }

    /// <summary>
    /// The lock stays active when the turret moves and returns to neutral.
    /// </summary>
    [Fact]
    public void TryGetTelegram_LockedTurretStopsMoving_StaysLocked()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device.SetOutput(4, 1.0f);
        device.SetOutput(1, 1.0f);
        device.SetOutput(1, 0.0f);

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3].Should().Be(0x02);
    }

    /// <summary>
    /// The turret nibble follows the value for the whole range, with and without lock.
    /// </summary>
    [Fact]
    public void TryGetTelegram_TurretSweep_MatchesExpectedNibble()
    {
        foreach (bool locked in new[] { false, true })
        {
            MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
            device.SetOutput(4, locked ? 1.0f : 0.0f);

            for (int step = -100; step <= 100; step++)
            {
                float value = step / 100.0f;
                device.SetOutput(1, value);

                device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
                (payload[3] & 0x0f).Should().Be(ExpectedTurretNibble(-value, locked));
            }
        }
    }

    /// <summary>
    /// A reconnect resets the turret lock.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_AfterLock_TurretUnlocked()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device.SetOutput(4, 1.0f);

        // the connect itself is not under test, only the reset that happens before it
        try
        {
            await device.ConnectAsync(false, _ => { }, [], false, false, CancellationToken.None);
        }
        catch (Exception)
        {
            // ignored: no bluetooth service is available in the test
        }

        device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
        payload[3].Should().Be(0x00);
    }

    /// <summary>
    /// Repeated calls without a change keep returning true with the same payload.
    /// </summary>
    [Fact]
    public void TryGetTelegram_RepeatedCalls_SamePayload()
    {
        MK5 device = new MK5("MK5", MK5.Device, _deviceRepository.Object, _bluetoothLEService.Object, _mkPlatformService, _manager.Object);
        device.SetOutput(0, 1.0f);

        for (int i = 0; i < 10; i++)
        {
            device.TryGetTelegram(false, out byte[] payload).Should().BeTrue();
            payload[3..5].Should().Equal(0xf0, 0x00);
        }
    }

    /// <summary>
    /// The turret nibble of the former implementation: the (inverted) value mapped to a nibble, the lock nibble when neutral.
    /// </summary>
    private static byte ExpectedTurretNibble(float invertedValue, bool locked)
    {
        const float threshold = 1f / 7;

        if (invertedValue <= -threshold)
        {
            return (byte)(0x0f & (byte)Math.Min(7, -invertedValue * 7));
        }

        if (invertedValue >= threshold)
        {
            return (byte)(0x0f & (byte)Math.Min(15, invertedValue * 7 + 8));
        }

        return locked ? (byte)0x02 : (byte)0x00;
    }
}
