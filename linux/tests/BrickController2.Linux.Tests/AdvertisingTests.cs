// Tests of advertising: AD bytes, management protocol encoders, transports, selection and the advertiser device.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Droid.PlatformServices.DeviceManagement.CaDA;
using BrickController2.Droid.PlatformServices.DeviceManagement.JieStar;
using BrickController2.Droid.PlatformServices.DeviceManagement.MouldKing;
using BrickController2.Droid.PlatformServices.DeviceManagement.PowerBox;
using BrickController2.Linux.BlueZ;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.Composition;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests;

public class AdvertisementBuilderTests
{
    [Fact]
    public void TelegramOfTheNonConnectableKindIsTheManufacturerDataAlone()
    {
        // no Flags field: the manufacturer data starts at PDU byte 12, the position the Android platform services whiten for
        var bytes = AdvertisementBuilder.Build(0xFFF0, [0xAA, 0xBB]);

        bytes.Should().Equal(0x05, 0xFF, 0xF0, 0xFF, 0xAA, 0xBB);
    }

    [Fact]
    public void CaDARev2TelegramGetsTheFlagsField()
    {
        // the Rev2 telegram (company id 0xC200, 16 bytes) is not whitened for a position and needs the Flags field
        var bytes = AdvertisementBuilder.Build(CaDAProtocol.ManufacturerID, new byte[16]);

        bytes.Take(3).Should().Equal(0x02, 0x01, 0x06);
        bytes.Length.Should().Be(3 + 4 + 16);
    }

    /// <summary>
    /// PDU byte of the first payload byte: 2 bytes header + 6 bytes advertiser address + the AD structure in front of it.
    /// </summary>
    private static int PayloadPduPosition(ushort manufacturerId, byte[] payload)
    {
        var ad = AdvertisementBuilder.Build(manufacturerId, payload);
        return 2 + 6 + ad.Length - payload.Length;
    }

    public static IEnumerable<object[]> WhitenedFamilies()
    {
        // the real payloads of the platform services, which whiten for AdvertisingHeaderOffset.WithoutFlags
        new MKPlatformService().TryGetRfPayload(new byte[10], out var mk);
        new JieStarPlatformService().TryGetRfPayload(0x12, new byte[10], out var jiestar);
        new PowerBoxPlatformService().TryGetRfPayload(new byte[10], out var powerBox);
        new CaDAPlatformService().TryGetRfPayload(new byte[18], out var cadaRev1);
        yield return ["MouldKing", MKProtocol.ManufacturerID, mk];
        yield return ["JieStar", JieStarProtocol.ManufacturerID, jiestar];
        yield return ["PowerBox", PowerBoxProtocol.ManufacturerID, powerBox];
        yield return ["CaDA Rev1", CaDAProtocol.ManufacturerID, cadaRev1];
    }

    [Theory]
    [MemberData(nameof(WhitenedFamilies))]
    public void WhitenedFamiliesStartAtPduByte12(string family, ushort manufacturerId, byte[] payload)
    {
        family.Should().NotBeEmpty();
        PayloadPduPosition(manufacturerId, payload).Should().Be(AdvertisingHeaderOffset.WithoutFlags).And.Be(12);
    }

    [Fact]
    public void CaDARev2StartsAtPduByte15()
    {
        PayloadPduPosition(CaDAProtocol.ManufacturerID, new byte[16]).Should().Be(AdvertisingHeaderOffset.WithFlags).And.Be(15);
    }

    [Fact]
    public void AndroidPlatformServicePayloadFitsIntoTheAdvertisement()
    {
        // the payload MK devices send is what the (reused) Android platform service produces: 24 bytes
        new MKPlatformService().TryGetRfPayload(new byte[40], out var payload).Should().BeTrue();

        AdvertisementBuilder.Build(0xF0FF, payload).Length.Should().Be(28);
    }

    [Fact]
    public void TooLongDataIsRejectedWithAClearError()
    {
        var act = () => AdvertisementBuilder.Build(0x1234, new byte[28]);

        act.Should().Throw<ArgumentException>().WithMessage("*32 bytes*31*");
    }
}

public class MgmtProtocolTests
{
    [Fact]
    public void CommandHeaderIsOpcodeIndexLengthLittleEndian()
    {
        MgmtProtocol.Command(0x003D, 0, []).Should().Equal(0x3D, 0x00, 0x00, 0x00, 0x00, 0x00);
        MgmtProtocol.Command(0x0001, MgmtProtocol.NoController, [1, 2]).Should().Equal(0x01, 0x00, 0xFF, 0xFF, 0x02, 0x00, 1, 2);
    }

    [Fact]
    public void AddAdvertisingGoldenBytes()
    {
        var packet = MgmtProtocol.AddAdvertising(0, 5, 0, [0x02, 0x01, 0x06]);

        packet.Should().Equal(
            0x3E, 0x00,             // opcode
            0x00, 0x00,             // controller 0
            0x0E, 0x00,             // 14 parameter bytes
            0x05,                   // instance
            0x00, 0x00, 0x00, 0x00, // flags
            0x00, 0x00,             // duration
            0x00, 0x00,             // timeout
            0x03,                   // adv data length
            0x00,                   // scan response length
            0x02, 0x01, 0x06);
    }

    [Fact]
    public void RemoveAdvertisingGoldenBytes() => MgmtProtocol.RemoveAdvertising(1, 7).Should().Equal(0x3F, 0x00, 0x01, 0x00, 0x01, 0x00, 0x07);

    [Fact]
    public void ExtendedParametersAndDataGoldenBytes()
    {
        MgmtProtocol.AddExtendedAdvertisingParameters(0, 2, MgmtProtocol.FlagParamIntervals, 32, 32, 127).Should().Equal(
            0x54, 0x00, 0x00, 0x00, 0x12, 0x00,
            0x02,
            0x00, 0x40, 0x00, 0x00, // flags 0x4000 (bit 14)
            0x00, 0x00, 0x00, 0x00,
            0x20, 0x00, 0x00, 0x00, // min interval
            0x20, 0x00, 0x00, 0x00, // max interval
            0x7F);
        MgmtProtocol.AddExtendedAdvertisingData(0, 2, [0xAA]).Should().Equal(0x55, 0x00, 0x00, 0x00, 0x04, 0x00, 0x02, 0x01, 0x00, 0xAA);
    }

    [Theory]
    [InlineData(20, 0x20u)]  // 20 ms = 32 units of 0.625 ms
    [InlineData(100, 160u)]
    [InlineData(1, 0x20u)]   // never below the BLE minimum
    public void IntervalUnits(int ms, uint expected) => MgmtProtocol.IntervalUnits(ms).Should().Be(expected);

    [Fact]
    public void CommandCompleteAndStatusAreParsed()
    {
        // Command Complete (0x0001) for opcode 0x003D, status 0, 2 return bytes
        var complete = new byte[] { 0x01, 0x00, 0x00, 0x00, 0x05, 0x00, 0x3D, 0x00, 0x00, 0xAA, 0xBB };
        var reply = MgmtProtocol.ParseReply(complete)!;
        reply.Opcode.Should().Be(0x003D);
        reply.Status.Should().Be(0);
        reply.Parameters.Should().Equal(0xAA, 0xBB);

        // Command Status (0x0002) with status 0x0D
        var status = new byte[] { 0x02, 0x00, 0x00, 0x00, 0x03, 0x00, 0x3E, 0x00, 0x0D };
        MgmtProtocol.ParseReply(status)!.Status.Should().Be(0x0D);

        // an unrelated event (New Settings 0x0006) and truncated packets are ignored
        MgmtProtocol.ParseReply([0x06, 0x00, 0x00, 0x00, 0x04, 0x00, 1, 0, 0, 0]).Should().BeNull();
        MgmtProtocol.ParseReply([0x01, 0x00]).Should().BeNull();
    }

    [Fact]
    public void AdvertisingFeaturesAreDecoded()
    {
        // supported flags 0x7FFF, max adv data 31, max scan rsp 31, max instances 5, 0 current instances
        var features = MgmtProtocol.ParseAdvertisingFeatures([0xFF, 0x7F, 0x00, 0x00, 31, 31, 5, 0])!;

        features.SupportedFlags.Should().Be(0x7FFF);
        features.MaxAdvDataLength.Should().Be(31);
        features.MaxInstances.Should().Be(5);
        features.SupportsIntervals.Should().BeTrue();
        MgmtProtocol.ParseAdvertisingFeatures([1, 2]).Should().BeNull();
    }

    [Fact]
    public void StatusTextKnowsCommonCodes()
    {
        MgmtProtocol.StatusText(0x0D).Should().Be("invalid parameters");
        MgmtProtocol.StatusText(0x99).Should().Contain("99");
    }
}

/// <summary>
/// Management channel that answers from a script and records what was sent.
/// </summary>
internal sealed class FakeMgmtChannel : IMgmtChannel
{
    public List<byte[]> Sent { get; } = [];
    public byte[] FeatureBytes { get; set; } = [0xFF, 0x7F, 0x00, 0x00, 31, 31, 5, 0];
    public byte FailWithStatus { get; set; }

    /// <summary>
    /// Number of leading non-read commands that fail with <see cref="FailWithStatus"/> before it is reset to success.
    /// </summary>
    public int FailuresBeforeSuccess { get; set; } = int.MaxValue;

    public MgmtReply Execute(byte[] packet, ushort opcode)
    {
        Sent.Add(packet);
        if (opcode == MgmtProtocol.OpReadAdvertisingFeatures)
        {
            return new MgmtReply(opcode, 0, FeatureBytes);
        }

        // a scripted number of failures, then success
        var failing = FailWithStatus != 0 && FailuresBeforeSuccess-- > 0;
        return new MgmtReply(opcode, failing ? FailWithStatus : (byte)0, []);
    }

    public void Dispose()
    {
    }
}

public class AdvertisingTransportTests
{
    [Fact]
    public void MgmtTransportUsesTheControllersInstanceRange()
    {
        var transport = MgmtAdvertisingTransport.TryCreate(new FakeMgmtChannel(), 0)!;

        transport.MaxInstances.Should().Be(5);
        transport.Name.Should().Be("mgmt");
    }

    [Fact]
    public void ControllerWithoutAdvertisingYieldsNoTransport()
    {
        MgmtAdvertisingTransport.TryCreate(new FakeMgmtChannel { FeatureBytes = [0, 0, 0, 0, 31, 31, 0, 0] }, 0).Should().BeNull();
    }

    [Fact]
    public async Task WithIntervalSupportEveryUpdateSendsTheParametersWithTheTimeoutAndThenTheData()
    {
        // the parameters reset the kernel lifetime of the instance (a data command alone does not), so they go first every time
        var channel = new FakeMgmtChannel();
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0, runTimer: false)!;
        channel.Sent.Clear();

        await transport.SetAsync(5, 0xF0FF, [1, 2], AdvertisingInterval.Min, TxPowerLevel.Max);
        await transport.SetAsync(5, 0xF0FF, [3, 4], AdvertisingInterval.Min, TxPowerLevel.Max);

        channel.Sent.Select(p => BitConverter.ToUInt16(p, 0)).Should().Equal(
            MgmtProtocol.OpAddExtAdvParams, MgmtProtocol.OpAddExtAdvData, MgmtProtocol.OpAddExtAdvParams, MgmtProtocol.OpAddExtAdvData);
        // flags: intervals (bit 14) + timeout (bit 13); timeout 3 s at offset 7 of the parameters (packet offset 13)
        BitConverter.ToUInt32(channel.Sent[0], 7).Should().Be(0x6000u);
        BitConverter.ToUInt16(channel.Sent[0], 13).Should().Be(3);
        // the second data packet carries the new payload inside the manufacturer data (no Flags field for a whitened telegram)
        channel.Sent[3].TakeLast(6).Should().Equal(0x05, 0xFF, 0xFF, 0xF0, 3, 4);
    }

    [Fact]
    public async Task WithoutIntervalSupportAddAdvertisingIsUsedForEveryUpdate()
    {
        var channel = new FakeMgmtChannel { FeatureBytes = [0x0F, 0x00, 0x00, 0x00, 31, 31, 3, 0] };
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0)!;
        channel.Sent.Clear();

        await transport.SetAsync(3, 0xF0FF, [1], AdvertisingInterval.Min, TxPowerLevel.Max);
        await transport.SetAsync(3, 0xF0FF, [2], AdvertisingInterval.Min, TxPowerLevel.Max);
        await transport.RemoveAsync(3);

        channel.Sent.Select(p => BitConverter.ToUInt16(p, 0)).Should().Equal(MgmtProtocol.OpAddAdvertising, MgmtProtocol.OpAddAdvertising, MgmtProtocol.OpRemoveAdvertising);
        // the legacy command carries the kernel timeout (3 s) at offset 7 of its parameters (packet offset 13)
        BitConverter.ToUInt16(channel.Sent[0], 13).Should().Be(3);
    }

    [Fact]
    public async Task BusyControllerIsRetriedUntilTheAddSucceeds()
    {
        // 0x03 = "Failed": the controller refused because a scan was just started (measured on the Raspberry Pi 5)
        var channel = new FakeMgmtChannel { FeatureBytes = [0x0F, 0x00, 0x00, 0x00, 31, 31, 3, 0] };
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0)!;
        channel.Sent.Clear();
        channel.FailWithStatus = 0x03;
        channel.FailuresBeforeSuccess = 2;

        await transport.SetAsync(3, 0xF0FF, [1], AdvertisingInterval.Min, TxPowerLevel.Max);

        channel.Sent.Should().HaveCount(3);
    }

    [Fact]
    public async Task RemovingAnInstanceThatWasNeverAddedIsNotAnError()
    {
        var channel = new FakeMgmtChannel();
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0)!;
        channel.FailWithStatus = 0x0D;

        var act = () => transport.RemoveAsync(5);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task KernelErrorsBecomeExceptionsWithReadableText()
    {
        var channel = new FakeMgmtChannel();
        var transport = MgmtAdvertisingTransport.TryCreate(channel, 0)!;
        channel.FailWithStatus = 0x0D;

        var act = () => transport.SetAsync(5, 1, [1], AdvertisingInterval.Min, TxPowerLevel.Max);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*invalid parameters*");
    }

    [Fact]
    public async Task BlueZTransportForwardsToTheClientWithTheIntervalInMilliseconds()
    {
        var client = new FakeBlueZClient();
        var transport = new BlueZAdvertisingTransport(client);

        await transport.SetAsync(1, 0xF0FF, [0xAB], AdvertisingInterval.Min, TxPowerLevel.Max);
        await transport.RemoveAsync(1);

        client.Calls.Should().Equal("adv 1 F0FF AB 20", "unadv 1");
    }

    [Fact]
    public async Task BlueZTransportBroadcastsWhitenedTelegramsAndAdvertisesRev2AsPeripheral()
    {
        // "broadcast" never gets a Flags field from BlueZ (the data starts at PDU byte 12); "peripheral" is connectable
        var client = new FakeBlueZClient();
        var transport = new BlueZAdvertisingTransport(client);

        await transport.SetAsync(1, 0xFFF0, [0xAB, 0xCD], AdvertisingInterval.Min, TxPowerLevel.Max);
        await transport.SetAsync(2, CaDAProtocol.ManufacturerID, new byte[16], AdvertisingInterval.Min, TxPowerLevel.Max);

        client.AdvertisementConnectable.Should().Equal(false, true);
    }

    [Fact]
    public async Task FallingBackFromAutoToBlueZIsLoggedAsAWarning()
    {
        var logger = new CapturingLogger();

        await AdvertisingTransportSelector.SelectAsync(AdvertiserKind.Auto, () => null,
            () => Task.FromResult<IAdvertisingTransport?>(new BlueZAdvertisingTransport(new FakeBlueZClient())), logger);

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("falls back to BlueZ");
    }

    [Fact]
    public async Task AskingForBlueZExplicitlyDoesNotWarn()
    {
        var logger = new CapturingLogger();

        await AdvertisingTransportSelector.SelectAsync(AdvertiserKind.BlueZ, () => null,
            () => Task.FromResult<IAdvertisingTransport?>(new BlueZAdvertisingTransport(new FakeBlueZClient())), logger);

        logger.Warnings.Should().BeEmpty();
    }

    /// <summary>
    /// Logger that keeps the warnings.
    /// </summary>
    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Theory]
    [InlineData(AdvertiserKind.Auto, true, true, "mgmt")]
    [InlineData(AdvertiserKind.Auto, false, true, "bluez")]
    [InlineData(AdvertiserKind.Auto, false, false, null)]
    [InlineData(AdvertiserKind.Mgmt, true, true, "mgmt")]
    [InlineData(AdvertiserKind.Mgmt, false, true, null)]
    [InlineData(AdvertiserKind.BlueZ, true, true, "bluez")]
    [InlineData(AdvertiserKind.BlueZ, true, false, null)]
    public async Task SelectionFollowsTheSettingAndWhatIsAvailable(AdvertiserKind kind, bool mgmtOk, bool bluezOk, string? expected)
    {
        var client = new FakeBlueZClient();
        var chosen = await AdvertisingTransportSelector.SelectAsync(
            kind,
            () => mgmtOk ? MgmtAdvertisingTransport.TryCreate(new FakeMgmtChannel(), 0) : null,
            () => Task.FromResult<IAdvertisingTransport?>(bluezOk ? new BlueZAdvertisingTransport(client) : null),
            NullLogger.Instance);

        chosen?.Name.Should().Be(expected);
        (chosen is null).Should().Be(expected is null);
    }
}

public class LinuxAdvertiserDeviceTests
{
    private sealed class RecordingTransport(int max = 3) : IAdvertisingTransport
    {
        public List<string> Log { get; } = [];
        public string Name => "rec";
        public int MaxInstances => max;

        public Task SetAsync(int instance, ushort manufacturerId, byte[] data, AdvertisingInterval interval, TxPowerLevel txPower)
        {
            Log.Add($"set {instance} {manufacturerId:X4} {Convert.ToHexString(data)}");
            return Task.CompletedTask;
        }

        public Task RemoveAsync(int instance)
        {
            Log.Add($"remove {instance}");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task StartUpdateStopMapToOneInstanceFromTheTop()
    {
        var transport = new RecordingTransport();
        var pool = new AdvertisingInstancePool();
        var device = new LinuxAdvertiserDevice(transport, pool, NullLogger.Instance);

        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 0xF0FF, [1]);
        await device.UpdateAdvertisedDataAsync(0xF0FF, [2]);
        await device.StopAdvertiseAsync();
        await device.StopAdvertiseAsync(); // idempotent
        device.Dispose();                  // idempotent

        transport.Log.Should().Equal("set 3 F0FF 01", "set 3 F0FF 02", "remove 3");
        device.Instance.Should().BeNull();
    }

    [Fact]
    public async Task UpdateWhileStoppedDoesNothing()
    {
        var transport = new RecordingTransport();
        var device = new LinuxAdvertiserDevice(transport, new AdvertisingInstancePool(), NullLogger.Instance);

        await device.UpdateAdvertisedDataAsync(0xF0FF, [2]);

        transport.Log.Should().BeEmpty();
    }

    [Fact]
    public async Task ParallelAdvertisersGetDistinctInstancesAndRunOutGracefully()
    {
        var transport = new RecordingTransport(max: 2);
        var pool = new AdvertisingInstancePool();
        var devices = Enumerable.Range(0, 3).Select(_ => new LinuxAdvertiserDevice(transport, pool, NullLogger.Instance)).ToList();

        await devices[0].StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 1, [1]);
        await devices[1].StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 1, [1]);
        var act = () => devices[2].StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 1, [1]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*No free advertising instance*");
        new[] { devices[0].Instance, devices[1].Instance }.Should().BeEquivalentTo([2, 1]);

        await devices[0].StopAdvertiseAsync();
        await devices[2].StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 1, [1]);
        devices[2].Instance.Should().Be(2, "a released number is reused");
    }

    [Fact]
    public async Task OversizedDataIsRejectedBeforeAnythingIsReserved()
    {
        var transport = new RecordingTransport();
        var pool = new AdvertisingInstancePool();
        var device = new LinuxAdvertiserDevice(transport, pool, NullLogger.Instance);

        var act = () => device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 1, new byte[30]);

        await act.Should().ThrowAsync<ArgumentException>();
        device.Instance.Should().BeNull();
        transport.Log.Should().BeEmpty();
        pool.Acquire(3).Should().Be(3);
    }
}
