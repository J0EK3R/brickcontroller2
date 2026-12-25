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

/// <summary>
/// The supported path: a fake stick that speaks protocol 1.2.
/// </summary>
public sealed class StickFirmwareFeaturesProtocol12Tests : IDisposable
{
    private readonly string _folder = System.IO.Directory.CreateTempSubdirectory("bc2-p12").FullName;
    private readonly BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick.FakeStickLocator _fake = new();
    private readonly Protocol12Locator _locator;
    private readonly BrickController2.Linux.Platform.JsonPreferencesService _prefs;
    private readonly LinuxStickService _service;
    private readonly StickFirmwareFeatures _features;

    public StickFirmwareFeaturesProtocol12Tests()
    {
        _fake.Ports["/dev/ttyACM1"] = new BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick.FakeStickDevice(new BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick.ManualTimeProvider());
        _locator = new Protocol12Locator(_fake);
        _prefs = new BrickController2.Linux.Platform.JsonPreferencesService(System.IO.Path.Combine(_folder, "p.json"));
        _service = new LinuxStickService(_locator, _prefs, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, pollInterval: TimeSpan.FromMilliseconds(20));
        _features = new StickFirmwareFeatures(_service);
    }

    public void Dispose()
    {
        _service.Dispose();
        System.IO.Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Stats_are_read_and_the_reset_flag_is_sent()
    {
        var stats = await _features.GetStatsAsync(reset: true);

        _features.Supported.Should().BeTrue();
        stats.SetUpdates.Should().Be(4800);
        stats.UpdateUsTotal.Should().Be(2928000);
        stats.GattDrops.Should().Be(7);
        (await _features.GetStatsAsync(reset: false)).FramesRx.Should().Be(5000);
        _locator.State.StatsResets.Should().Equal(true, false);
    }

    [Fact]
    public async Task Tuning_values_are_read_and_changed()
    {
        (await _features.GetTuningAsync("chanMap")).Should().Be(7);
        (await _features.SetTuningAsync("chanMap", 2)).Should().Be(2);
        (await _features.SetTuningAsync("intervalSpread", 40)).Should().Be(40);

        (await _features.GetTuningAsync("chanMap")).Should().Be(2);
        (await _features.GetTuningAsync("updateMode")).Should().Be(0);
        _locator.State.Tuning[2].Should().Be(40);
    }

    [Fact]
    public async Task An_error_status_of_the_firmware_becomes_a_stick_error()
    {
        _locator.State.Tuning.Remove(3); // the fake now refuses key 3 like an unknown key

        var read = () => _features.GetTuningAsync("updateMode");

        (await read.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("stick_error");
    }
}
