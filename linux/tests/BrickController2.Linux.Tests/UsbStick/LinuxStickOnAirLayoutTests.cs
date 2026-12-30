// LinuxStickOnAirLayoutTests: pins where the manufacturer data lands on air for every advertising device kind of the Linux host
// when it goes out through the stick (flags choice of SET_START), and that it is the same place as on the kernel advertiser path.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.DeviceManagement.MouldKing;
using BrickController2.Droid.PlatformServices.DeviceManagement.CaDA;
using BrickController2.Droid.PlatformServices.DeviceManagement.JieStar;
using BrickController2.Droid.PlatformServices.DeviceManagement.MouldKing;
using BrickController2.Droid.PlatformServices.DeviceManagement.PowerBox;
using BrickController2.Linux.Bluetooth;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.Protocols;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// The platform services of the Linux host whiten the telegrams for PDU byte 12 (no Flags field). The stick must therefore be asked
/// for no Flags field for them; only the CaDA Rev2 telegram needs one.
/// </summary>
public sealed class LinuxStickOnAirLayoutTests
{
    /// <summary>
    /// The real payloads of the platform services (as AdvertisementBuilderTests uses them) plus the CaDA Rev2 telegram.
    /// </summary>
    public static IEnumerable<object[]> Families()
    {
        new MKPlatformService().TryGetRfPayload(new byte[10], out var mk);
        new JieStarPlatformService().TryGetRfPayload(0x12, new byte[10], out var jiestar);
        new PowerBoxPlatformService().TryGetRfPayload(new byte[10], out var powerBox);
        new CaDAPlatformService().TryGetRfPayload(new byte[18], out var cadaRev1);
        yield return ["MouldKing", MKProtocol.ManufacturerID, mk, false];
        yield return ["JieStar", JieStarProtocol.ManufacturerID, jiestar, false];
        yield return ["PowerBox", PowerBoxProtocol.ManufacturerID, powerBox, false];
        yield return ["CaDA Rev1", CaDAProtocol.ManufacturerID, cadaRev1, false];
        yield return ["CaDA Rev2", CaDAProtocol.ManufacturerID, new byte[16], true];
    }

    /// <summary>
    /// PDU byte of the first manufacturer data byte: 2 header + 6 AdvA + (3 flags) + 4 length/type/company.
    /// </summary>
    private static int StickPosition(byte flags) => 2 + 6 + ((flags & StickProtocol.SetFlagsWithAdFlags) != 0 ? 3 : 0) + 4;

    [Theory]
    [MemberData(nameof(Families))]
    public async Task EveryFamilyStartsWhereTheKernelPathPutsIt(string family, ushort manufacturerId, byte[] payload, bool flagsExpected)
    {
        family.Should().NotBeEmpty();
        using var rig = new StickRig();
        var device = rig.Service.TryCreateAdvertiserDevice()!;

        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, manufacturerId, payload);

        var set = rig.Stick!.Sets.Single().Value;
        (set.Flags & StickProtocol.SetFlagsWithAdFlags).Should().Be(flagsExpected ? 1 : 0);
        set.Data.Should().Equal(payload, "the telegram is neither cut nor shifted in the transport");
        var kernel = AdvertisementBuilder.Build(manufacturerId, payload);
        StickPosition(set.Flags).Should().Be(2 + 6 + kernel.Length - payload.Length, "stick and kernel put the data at the same PDU byte");
        StickPosition(set.Flags).Should().Be(flagsExpected ? 15 : 12);
    }

    [Fact]
    public async Task ALongWhitenedPayloadIsAcceptedWithoutFlags()
    {
        using var rig = new StickRig();
        var device = rig.Service.TryCreateAdvertiserDevice()!;
        var payload = Enumerable.Range(1, 27).Select(i => (byte)i).ToArray();

        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, MKProtocol.ManufacturerID, payload);

        rig.Stick!.Sets.Single().Value.Data.Should().Equal(payload);
    }

    [Fact]
    public async Task APayloadBeyondTheLimitIsRefusedAndNothingIsSent()
    {
        using var rig = new StickRig();
        var device = rig.Service.TryCreateAdvertiserDevice()!;

        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, MKProtocol.ManufacturerID, new byte[28]);

        rig.Stick!.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task AnOversizedUpdateIsIgnored()
    {
        using var rig = new StickRig();
        var device = rig.Service.TryCreateAdvertiserDevice()!;
        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, MKProtocol.ManufacturerID, new byte[20]);

        // 28 bytes exceed even the 27 bytes of a set without Flags field
        await device.UpdateAdvertisedDataAsync(MKProtocol.ManufacturerID, new byte[28]);

        rig.Stick!.Sets.Single().Value.Data.Length.Should().Be(20, "the oversized update is ignored");
    }

    [Fact]
    public async Task UpdateOfTheSameKindSendsOnlyAnUpdate()
    {
        using var rig = new StickRig();
        var device = rig.Service.TryCreateAdvertiserDevice()!;
        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, MKProtocol.ManufacturerID, new byte[10]);
        var starts = rig.Stick!.Requests(StickProtocol.TypeSetStart).Count;

        await device.UpdateAdvertisedDataAsync(MKProtocol.ManufacturerID, [9, 9, 9]);

        rig.Stick.Requests(StickProtocol.TypeSetStart).Count.Should().Be(starts);
        rig.Stick.Requests(StickProtocol.TypeSetUpdate).Should().HaveCount(1);
        rig.Stick.Sets.Single().Value.Data.Should().Equal(9, 9, 9);
    }

    [Fact]
    public async Task UpdateToAnotherKindRestartsTheSetWithNewFlags()
    {
        using var rig = new StickRig();
        var device = rig.Service.TryCreateAdvertiserDevice()!;
        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, MKProtocol.ManufacturerID, new byte[10]);

        await device.UpdateAdvertisedDataAsync(CaDAProtocol.ManufacturerID, new byte[16]);

        rig.Stick!.Requests(StickProtocol.TypeSetStop).Should().HaveCount(1);
        rig.Stick.Requests(StickProtocol.TypeSetStart).Should().HaveCount(2);
        rig.Stick.Sets.Single().Value.Flags.Should().Be(StickProtocol.SetFlagsWithAdFlags);
        rig.Stick.Sets.Single().Value.Mfr.Should().Be(CaDAProtocol.ManufacturerID);
    }

    [Fact]
    public async Task ReplugResumesTheSetWithTheSameFlags()
    {
        using var rig = new StickRig();
        var device = rig.Service.TryCreateAdvertiserDevice()!;
        await device.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, MKProtocol.ManufacturerID, new byte[10]);
        await StickRig.UntilAsync(() => rig.Stick!.Sets.Count == 1);

        rig.Unplug();
        await StickRig.UntilAsync(() => rig.Service.GetStatus().State == "lost");
        var again = rig.Plug();

        (await StickRig.UntilAsync(() => again.Sets.Count == 1)).Should().BeTrue();
        again.Sets.Single().Value.Flags.Should().Be(StickProtocol.SetFlagsNoAdFlags);
    }
}
