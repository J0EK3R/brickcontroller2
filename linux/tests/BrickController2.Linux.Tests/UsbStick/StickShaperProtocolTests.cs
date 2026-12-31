// Tests of the protocol 1.3 side of the Linux stick path: STATS_RSP with the shaper counters, the shaper tuning keys,
// the usable sets (virtual sets) in the status and the lease limit of 16 devices.
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// Pure codec tests with the golden vectors of docs/protocol.md (section 25/26 of the ble-usb-advertiser repository).
/// </summary>
public sealed class StickShaperCodecTests
{
    // STATS_RSP payload of the golden vector: the ten counters of protocol 1.2 plus slots, completes, timeouts, gap max, stop_late.
    private static readonly byte[] Stats60 = Convert.FromHexString(
        "C0D40100" + "88130000" + "02000000" + "03000000" + "C0120000" + "01000000" + "62020000" + "BA040000" + "80AD2C00" + "00000000"
        + "C0120000" + "B6120000" + "03000000" + "A0000000" + "00000000");

    [Fact]
    public void A_60_byte_answer_carries_the_shaper_counters()
    {
        var stats = StickFirmwareCodec.DecodeStats(Stats60)!;

        stats.SetUpdates.Should().Be(4800);
        stats.ShaperSlots.Should().Be(4800);
        stats.ShaperCompletes.Should().Be(4790);
        stats.ShaperSlotTimeouts.Should().Be(3);
        stats.ShaperGapMsMax.Should().Be(160);
        stats.ShaperStopLate.Should().Be(0);
    }

    [Fact]
    public void A_40_byte_answer_leaves_the_shaper_counters_null()
    {
        var stats = StickFirmwareCodec.DecodeStats(Stats60.AsSpan(0, 40))!;

        stats.GattDrops.Should().Be(0);
        stats.ShaperSlots.Should().BeNull();
        stats.ShaperCompletes.Should().BeNull();
        stats.ShaperSlotTimeouts.Should().BeNull();
        stats.ShaperGapMsMax.Should().BeNull();
        stats.ShaperStopLate.Should().BeNull();
        StickFirmwareCodec.DecodeStats(Stats60.AsSpan(0, 59))!.ShaperSlots.Should().BeNull("a partial shaper block is not decoded");
    }

    [Fact]
    public void The_shaper_keys_have_the_numbers_and_ranges_of_the_protocol()
    {
        StickFirmwareCodec.Keys["shaperMode"].Should().Be(((byte)4, 0, 2, 1));
        StickFirmwareCodec.Keys["slotEvents"].Should().Be(((byte)5, 1, 8, 2));
        StickFirmwareCodec.Keys["minSends"].Should().Be(((byte)6, 1, 16, 3));
        StickFirmwareCodec.Keys["maxAgeMs"].Should().Be(((byte)7, 50, 5000, 400));
        StickFirmwareCodec.Keys["shaperState"].Key.Should().Be(8);
        // golden vector: SET_TUNING SHAPER_MODE = 2
        StickFirmwareCodec.SetTuningPayload(4, 2).Should().Equal(Convert.FromHexString("0402000000"));
    }
}

/// <summary>
/// The helpers against a fake stick that speaks protocol 1.3 (and one that stops at 1.2).
/// </summary>
public sealed class StickShaperFeaturesTests : IDisposable
{
    private readonly string _folder = System.IO.Directory.CreateTempSubdirectory("bc2-p13").FullName;
    private readonly FakeStickLocator _fake = new();
    private readonly Protocol12Locator _locator;
    private readonly BrickController2.Linux.Platform.JsonPreferencesService _prefs;
    private readonly LinuxStickService _service;
    private readonly StickFirmwareFeatures _features;

    public StickShaperFeaturesTests()
    {
        _fake.Ports["/dev/ttyACM1"] = new FakeStickDevice(new ManualTimeProvider()) { VirtualSets = 16 };
        _locator = new Protocol12Locator(_fake);
        _locator.State.Shaper = true;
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
    public async Task The_shaper_counters_are_read()
    {
        var stats = await _features.GetStatsAsync(reset: false);

        stats.ShaperSlots.Should().Be(4800);
        stats.ShaperCompletes.Should().Be(4790);
        stats.ShaperGapMsMax.Should().Be(160);
    }

    [Fact]
    public async Task The_shaper_keys_are_read_and_the_writable_ones_changed()
    {
        (await _features.GetTuningAsync("shaperMode")).Should().Be(1);
        (await _features.GetTuningAsync("shaperState")).Should().Be(0);

        (await _features.SetTuningAsync("shaperMode", 2)).Should().Be(2);
        (await _features.SetTuningAsync("minSends", 5)).Should().Be(5);
        (await _features.SetTuningAsync("maxAgeMs", 250)).Should().Be(250);

        _locator.State.Tuning[4].Should().Be(2);
        _locator.State.Tuning[6].Should().Be(5);
    }

    [Fact]
    public async Task The_read_only_key_is_refused_before_anything_is_sent()
    {
        (await _features.GetTuningAsync("shaperState")).Should().Be(0); // connects and learns the protocol

        var write = () => _features.SetTuningAsync("shaperState", 1);

        (await write.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
        _locator.State.Tuning[8].Should().Be(0);
    }

    [Fact]
    public async Task The_status_reports_16_usable_sets_for_a_1_3_stick()
    {
        (await _service.EnsureConnectedAsync(false)).Should().BeTrue();

        var capabilities = _service.GetStatus().Capabilities!;

        capabilities.MaxSets.Should().Be(5);
        capabilities.UsableSets.Should().Be(16);
        capabilities.MaxVirtualSets.Should().Be(16);
        capabilities.PhysicalSets.Should().Be(5);
        capabilities.ShaperFlags.Should().Be(3);
        _service.GetStatus().Protocol.Should().Be("1.3");
    }

    [Fact]
    public async Task Sixteen_devices_get_a_set_and_the_17th_is_refused()
    {
        var devices = Enumerable.Range(0, 16).Select(_ => _service.TryCreateAdvertiserDevice()).ToList();

        devices.Should().OnlyContain(d => d != null);
        _service.TryCreateAdvertiserDevice().Should().BeNull("all 16 sets are leased; the selector then falls back to the kernel advertiser");
        _service.GetStatus().Sets.Select(s => s.SetId).Distinct().Should().HaveCount(16);

        devices[0]!.Dispose();
        await RigWait(() => _service.TryCreateAdvertiserDevice() is not null);
    }

    private static Task<bool> RigWait(Func<bool> condition) => StickRig.UntilAsync(condition);
}

/// <summary>
/// The 1.2 firmware and the plain 5 set stick keep working: the shaper keys are not supported there.
/// </summary>
public sealed class StickWithoutShaperTests
{
    [Fact]
    public async Task A_stick_without_virtual_sets_reports_5_usable_sets()
    {
        using var rig = new StickRig();
        (await rig.Service.EnsureConnectedAsync(false)).Should().BeTrue();

        rig.Service.GetStatus().Capabilities!.UsableSets.Should().Be(5);
        rig.Service.GetStatus().Capabilities!.ShaperFlags.Should().Be(0);
    }

    [Fact]
    public async Task A_1_2_stick_answers_not_supported_for_the_shaper_keys()
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("bc2-p12b").FullName;
        try
        {
            var fake = new FakeStickLocator();
            fake.Ports["/dev/ttyACM1"] = new FakeStickDevice(new ManualTimeProvider());
            var locator = new Protocol12Locator(fake);
            using var service = new LinuxStickService(locator, new BrickController2.Linux.Platform.JsonPreferencesService(System.IO.Path.Combine(folder, "p.json")),
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, pollInterval: TimeSpan.FromMilliseconds(20));
            var features = new StickFirmwareFeatures(service);
            (await features.GetStatsAsync(false)).ShaperSlots.Should().BeNull();

            var read = () => features.GetTuningAsync("shaperMode");

            (await read.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("not_supported");
        }
        finally
        {
            System.IO.Directory.Delete(folder, recursive: true);
        }
    }
}
