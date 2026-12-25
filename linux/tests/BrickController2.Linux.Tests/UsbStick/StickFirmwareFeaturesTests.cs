// Tests of the protocol 1.2 helpers: golden vectors of docs/protocol.md section 21 (ble-usb-advertiser) and the answer of a firmware without them.
using System;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class StickFirmwareFeaturesTests
{
    private static readonly byte[] StatsResponse = Convert.FromHexString(
        "C0D40100" + "88130000" + "02000000" + "03000000" + "C0120000" + "01000000" + "62020000" + "BA040000" + "80AD2C00" + "00000000");

    [Fact]
    public void StatsPayload_is_the_reset_flag()
    {
        StickFirmwareCodec.StatsPayload(false).Should().Equal(0);
        StickFirmwareCodec.StatsPayload(true).Should().Equal(1);
    }

    [Fact]
    public void SetTuningPayload_matches_the_golden_vectors()
    {
        StickFirmwareCodec.SetTuningPayload(1, 6).Should().Equal(Convert.FromHexString("0106000000"));
        StickFirmwareCodec.SetTuningPayload(2, 40).Should().Equal(Convert.FromHexString("0228000000"));
    }

    [Fact]
    public void DecodeStats_reads_the_ten_counters_of_the_golden_vector()
    {
        var stats = StickFirmwareCodec.DecodeStats(StatsResponse)!;
        stats.UptimeMs.Should().Be(120000);
        stats.FramesRx.Should().Be(5000);
        stats.ParseErrors.Should().Be(2);
        stats.SetStarts.Should().Be(3);
        stats.SetUpdates.Should().Be(4800);
        stats.BleErrors.Should().Be(1);
        stats.UpdateUsLast.Should().Be(610);
        stats.UpdateUsMax.Should().Be(1210);
        stats.UpdateUsTotal.Should().Be(2928000);
        stats.GattDrops.Should().Be(0);
        StickFirmwareCodec.DecodeStats(new byte[39]).Should().BeNull();
    }

    [Fact]
    public void DecodeTuningValue_reads_the_value_of_the_ack_extra()
    {
        StickFirmwareCodec.DecodeTuningValue(Convert.FromHexString("0106000000")).Should().Be(6);
        StickFirmwareCodec.DecodeTuningValue(new byte[4]).Should().BeNull();
    }

    [Fact]
    public async Task A_firmware_without_protocol_1_2_is_reported_as_not_supported()
    {
        using var rig = new StickRig();
        var features = new StickFirmwareFeatures(rig.Service);
        (await rig.Service.EnsureConnectedAsync(false)).Should().BeTrue();

        features.Supported.Should().BeFalse(); // the fake firmware speaks 1.1
        var stats = () => features.GetStatsAsync(false);
        (await stats.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("not_supported");
    }

    [Fact]
    public async Task Without_a_stick_the_error_is_no_stick()
    {
        using var rig = new StickRig(plugged: false);
        var features = new StickFirmwareFeatures(rig.Service);
        var read = () => features.GetTuningAsync("chanMap");
        (await read.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("no_stick");
    }

    [Fact]
    public async Task Unknown_keys_and_out_of_range_values_are_refused_before_anything_is_sent()
    {
        using var rig = new StickRig();
        var features = new StickFirmwareFeatures(rig.Service);
        var unknown = () => features.SetTuningAsync("bogus", 1);
        (await unknown.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
        var range = () => features.SetTuningAsync("chanMap", 8);
        (await range.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
    }
}
