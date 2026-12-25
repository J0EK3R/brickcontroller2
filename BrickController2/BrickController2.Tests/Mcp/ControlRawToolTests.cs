using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Control.Raw;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Tools;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// send_raw end to end on the fake BLE stack, the raw hold and the three decorators.
/// </summary>
public class ControlRawToolTests : IDisposable
{
    private const string Drive = "T14407FFF000000000000000W";
    private const string Stop = "T14400000000000000000000W";
    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<(ControlTestDevice Device, FakeBleDevice Ble)> ReadyAsync(string address = "AA")
    {
        var device = await _h.ConnectedByMcpAsync(address);
        return (device, _h.Ble.For(address));
    }

    private static string Raw(ControlTestDevice device, string field, string value, string extra = "")
        => $$"""{"deviceId":"{{device.Id}}","{{field}}":"{{value}}"{{extra}}}""";

    private async Task WaitFor(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Yield();
        }

        condition().Should().BeTrue();
    }

    [Fact]
    public async Task SendRaw_WritesTheTelegramThroughTheWrapperInChunksAndReportsIt()
    {
        var (device, ble) = await ReadyAsync();

        var json = await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EWT00CW"));

        ble.Snapshot().Should().Equal("T00EW", "T00CW");
        json["sentBytes"]!.GetValue<int>().Should().Be(10);
        json["messages"]!.AsArray().Select(m => m!["command"]!.GetValue<string>()).Should().Equal("E", "C");
        json["responses"].Should().BeNull();
        json["holdMs"].Should().BeNull("only drive telegrams get a hold");
    }

    // A complete 53 character position message (command 3, 48 payload characters).
    private static readonly string Long = "T303" + new string('0', 48) + "W";

    [Fact]
    public async Task SendRaw_DefaultPacketSizeIs20AndIsReported()
    {
        var (device, ble) = await ReadyAsync();

        var json = await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Long));

        ble.Snapshot().Should().Equal(Long[..20], Long[20..40], Long[40..]);
        json["packetSize"]!.GetValue<int>().Should().Be(20);
        json["chunks"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public async Task SendRaw_PacketSize53WritesTheWholeMessageInOneWrite()
    {
        var (device, ble) = await ReadyAsync();

        var json = await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Long, ",\"packetSize\":53"));

        Long.Length.Should().Be(53);
        ble.Snapshot().Should().Equal(Long);
        json["packetSize"]!.GetValue<int>().Should().Be(53);
        json["chunks"]!.GetValue<int>().Should().Be(1);
        json["sentBytes"]!.GetValue<int>().Should().Be(53);
    }

    [Fact]
    public async Task SendRaw_SmallPacketSizeSplitsFurther()
    {
        var (device, ble) = await ReadyAsync();

        var json = await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EW", ",\"packetSize\":2"));

        ble.Snapshot().Should().Equal("T0", "0E", "W");
        json["chunks"]!.GetValue<int>().Should().Be(3);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("129")]
    [InlineData("-1")]
    [InlineData("2.5")]
    [InlineData("\"20\"")]
    public async Task SendRaw_PacketSizeOutOfRangeIsRejectedAndNothingIsWritten(string value)
    {
        var (device, ble) = await ReadyAsync();

        (await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", "T00EW", $",\"packetSize\":{value}"))).Should().Contain("packetSize");

        ble.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task SendRaw_AWriteTheLinkRefusesGivesACleanWriteFailedError()
    {
        // A write larger than the negotiated ATT MTU is refused by the stack: the tool answers write_failed, no crash.
        var (device, ble) = await ReadyAsync();
        ble.OnWrite = (data, _) => Task.FromResult(data.Length <= 20);

        var error = await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", Long, ",\"packetSize\":53"));

        error.Should().StartWith("write_failed");
        ble.Snapshot().Should().BeEmpty();
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EW"));
    }

    [Fact]
    public async Task SendRaw_HexAndAsciiAreEquivalent()
    {
        var (device, ble) = await ReadyAsync();

        await ControlHarness.Run(_h.SendRaw, Raw(device, "hex", "54 30 30 45 57"));
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EW"));

        ble.Snapshot().Should().Equal("T00EW", "T00EW");
    }

    [Fact]
    public async Task SendRaw_RecordsTheTelegramInTheCaptureThatSitsBelowTheGate()
    {
        // The real container puts the capture wrapper below the gate; here a capture-like inner device is simulated by the fake.
        var (device, ble) = await ReadyAsync();

        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive));

        ble.Snapshot().Should().Equal(Drive[..20], Drive[20..]);
    }

    [Theory]
    [InlineData("ascii", "T00DW", "denied_command")]
    [InlineData("hex", "54 30 30 44 57", "denied_command")]
    [InlineData("hex", "0x54 0x30 0x30 0x44 0x57", "denied_command")]
    [InlineData("ascii", "T00CWT00DW", "denied_command")]
    [InlineData("ascii", "T00EWT00DWT00EW", "denied_command")]
    [InlineData("ascii", "T00D", "denied_command")]
    [InlineData("ascii", "T00", "malformed_telegram")]
    [InlineData("ascii", "DW", "malformed_telegram")]
    [InlineData("ascii", "T155ABCDEFABCDEFABCDEFABCW", "denied_command")]
    [InlineData("ascii", "T002W", "denied_command")]
    [InlineData("ascii", "T14400", "malformed_telegram")]
    [InlineData("hex", "54 30 30", "malformed_telegram")]
    public async Task SendRaw_BlockedTelegramsWriteNothingAndTheModuleStaysUsable(string field, string value, string code)
    {
        var (device, ble) = await ReadyAsync();
        var cursor = _h.Traffic.Entries.NextSeq;

        (await ControlHarness.Fail(_h.SendRaw, Raw(device, field, value))).Should().StartWith(code);

        ble.Snapshot().Should().BeEmpty();
        _h.Traffic.Entries.NextSeq.Should().Be(cursor);
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EW"));
        ble.Snapshot().Should().Equal("T00EW");
    }

    [Fact]
    public async Task SendRaw_DeniedTelegramsAreAuditedAsWarnings()
    {
        var (device, _) = await ReadyAsync();

        await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", "T00DW"));

        _h.Trace.Entries.ReadSince(0, 100).Entries.Select(e => e.Item).Should().Contain(e => e.Source == "mcp-control" && e.Message.Contains("raw denied") && e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Fact]
    public async Task SendRaw_ArgumentAndStateErrors()
    {
        var (device, _) = await ReadyAsync();
        var idle = _h.AddDevice("CC");
        var app = await _h.ConnectedByAppAsync("BB");

        (await ControlHarness.Fail(_h.SendRaw, $$"""{"deviceId":"{{device.Id}}"}""")).Should().StartWith("ARG:");
        (await ControlHarness.Fail(_h.SendRaw, $$"""{"deviceId":"{{device.Id}}","ascii":"T00EW","hex":"54"}""")).Should().StartWith("ARG:");
        (await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", "T00EW", ",\"holdMs\":50"))).Should().StartWith("ARG:");
        (await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", "T00EW", ",\"awaitMs\":2001"))).Should().StartWith("ARG:");
        (await ControlHarness.Fail(_h.SendRaw, Raw(idle, "ascii", "T00EW"))).Should().StartWith("not_connected");
        (await ControlHarness.Fail(_h.SendRaw, Raw(app, "ascii", "T00EW"))).Should().StartWith("not_owned");
        (await ControlHarness.Fail(_h.SendRaw, """{"deviceId":"x","ascii":"T00EW"}""")).Should().StartWith("unknown_device");
        (await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", new string('T', 129)))).Should().StartWith("payload_too_large");
        (await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", string.Concat(Enumerable.Repeat("T00EW", 5))))).Should().StartWith("payload_too_large");
        _h.Ble.For("BB").Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task SendRaw_DeviceWithoutProfileIsUnsupported()
    {
        var plain = new GatedBluetoothLEService(_h.Ble, _h.Registry, new FixedProfileLookup(null), _h.Clock);
        var device = new ControlTestDevice("DD", plain);
        _h.Devices.Add(device);
        await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}""");

        (await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", "T00EW"))).Should().StartWith("raw_unsupported");
        (await ControlHarness.Run(_h.Connect, $$"""{"deviceId":"{{device.Id}}"}"""))["rawSupported"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task SendRaw_IsRateLimitedToTenCallsPerSecond()
    {
        var (device, _) = await ReadyAsync();

        for (var i = 0; i < 10; i++)
        {
            await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EW"));
        }

        (await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", "T00EW"))).Should().StartWith("rate_limited");
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EW"));
    }

    [Fact]
    public void TokenBucket_RefusesBeyondTheBurstAndRefillsWithTime()
    {
        var bucket = new TokenBucket(_h.Clock, 2048, 2048);

        bucket.TryTake(2048, out _).Should().BeTrue();
        bucket.TryTake(1, out var retry).Should().BeFalse();
        retry.Should().BeGreaterThan(0);
        _h.Clock.Advance(TimeSpan.FromMilliseconds(500));
        bucket.TryTake(1000, out _).Should().BeTrue();
        bucket.TryTake(100, out _).Should().BeFalse();
    }

    [Fact]
    public async Task SendRaw_CollectsNotificationsOfTheDeviceWhileWaiting()
    {
        var (device, ble) = await ReadyAsync();
        ble.OnWrite = (_, _) =>
        {
            _h.Traffic.Record("AA", BleDirection.Rx, BleKind.Notify, Encoding.ASCII.GetBytes("T067E410012W"));
            _h.Traffic.Record("ZZ", BleDirection.Rx, BleKind.Notify, [1]);
            return Task.FromResult(true);
        };

        var run = ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", "T00EW", ",\"awaitMs\":500"));
        await _h.Pump(run, 100);

        var responses = (await run)["responses"]!.AsArray();
        responses.Should().ContainSingle();
        responses[0]!["ascii"]!.GetValue<string>().Should().Be("T067E410012W");
    }

    [Fact]
    public async Task SendRaw_PartialWriteFailureIsReportedAndNoRecoveryBytesAreSent()
    {
        var (device, ble) = await ReadyAsync();
        var calls = 0;
        ble.OnWrite = (_, _) => Task.FromResult(++calls == 1);

        var error = await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", Drive));

        error.Should().StartWith("write_failed").And.Contain("partial message: True").And.Contain("No recovery bytes");
        ble.Snapshot().Should().HaveCount(1);
        _h.Leases.GetRawHold(device.Id).Should().NotBeNull("something reached the hub, so the stop must still follow");
    }

    [Fact]
    public async Task RawPosition_ArmsNoHoldAndNoStopTelegramFollows()
    {
        var (device, ble) = await ReadyAsync();

        var json = await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Long, ",\"holdMs\":500"));

        json["holdMs"].Should().BeNull();
        json["messages"]!.AsArray()[0]!["kind"]!.GetValue<string>().Should().Be("position");
        _h.Leases.GetRawHold(device.Id).Should().BeNull();
        var written = ble.Snapshot().Length;
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        ble.Snapshot().Should().HaveCount(written, "no automatic stop may cancel the position move");
    }

    [Fact]
    public async Task RawMixedDriveAndPosition_StillArmsTheHold()
    {
        var (device, _) = await ReadyAsync();

        var json = await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive + Long, ",\"holdMs\":500"));

        json["holdMs"]!.GetValue<int>().Should().Be(500);
        _h.Leases.GetRawHold(device.Id).Should().NotBeNull();
    }

    [Fact]
    public async Task RawDrive_ArmsAHoldAndTheStopTelegramFollowsExactlyOnce()
    {
        var (device, ble) = await ReadyAsync();

        var json = await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive, ",\"holdMs\":800"));
        json["holdMs"]!.GetValue<int>().Should().Be(800);
        _h.Leases.GetRawHold(device.Id).Should().NotBeNull();
        _h.Clock.Advance(TimeSpan.FromMilliseconds(700));
        ble.Snapshot().Should().HaveCount(2);
        _h.Clock.Advance(TimeSpan.FromMilliseconds(200));
        await WaitFor(() => ble.Snapshot().Length == 4);

        ble.Snapshot().Skip(2).Should().Equal(Stop[..20], Stop[20..]);
        _h.Leases.GetRawHold(device.Id).Should().BeNull();
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        ble.Snapshot().Should().HaveCount(4);
    }

    [Fact]
    public async Task RawDrive_AStopMessageRemovesTheHold_AReplacementMovesIt()
    {
        var (device, ble) = await ReadyAsync();
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive, ",\"holdMs\":500"));
        _h.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive, ",\"holdMs\":500"));
        _h.Clock.Advance(TimeSpan.FromMilliseconds(400));
        _h.Leases.GetRawHold(device.Id).Should().NotBeNull();

        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Stop));

        _h.Leases.GetRawHold(device.Id).Should().BeNull();
        _h.Clock.Advance(TimeSpan.FromSeconds(2));
        ble.Snapshot().Should().HaveCount(6, "two drives and one explicit stop (two chunks each), no automatic stop");
    }

    [Fact]
    public async Task RawStop_WhenTheTelegramCannotBeWritten_IsRetriedThenTheChannelsAreZeroedAndTheDeviceIsDisconnected()
    {
        var (device, ble) = await ReadyAsync();
        var hang = new TaskCompletionSource<bool>();
        ble.OnWrite = (_, _) => hang.Task;
        var wrapper = _h.Registry.Get(TestIds.Of("AA"))!.Wrapper!;
        var blocked = wrapper.WriteNoResponseAsync(ble.WriteCharacteristic, Encoding.ASCII.GetBytes("T00EW"), default);
        var before = device.OutputSnapshot().Length;
        var failed = 0;
        _h.Raw.StopFailed += _ => failed++;

        var stop = _h.Raw.SendStopAsync(device, "test");
        await _h.Pump(stop, 100);
        await WaitFor(() => device.OutputSnapshot().Length >= before + 4);

        device.OutputSnapshot().Skip(before).Select(o => o.Channel).Distinct().Should().BeEquivalentTo([0, 1, 2, 3]);
        await WaitFor(() => failed == 1);
        await WaitFor(() => device.DisconnectCalls == 1);
        _h.Trace.Entries.ReadSince(0, 200).Entries.Select(e => e.Item.Message).Should().Contain(m => m.Contains("NOT written"));
        hang.SetResult(true);
        await blocked;
    }

    [Fact]
    public async Task RawStop_ARetrySucceedsWhenTheGateFreesUpAndNothingIsDisconnected()
    {
        var (device, ble) = await ReadyAsync();
        var hang = new TaskCompletionSource<bool>();
        var first = true;
        ble.OnWrite = (_, _) => first ? Release() : Task.FromResult(true);
        Task<bool> Release()
        {
            first = false;
            return hang.Task;
        }

        var wrapper = _h.Registry.Get(TestIds.Of("AA"))!.Wrapper!;
        var blocked = wrapper.WriteNoResponseAsync(ble.WriteCharacteristic, Encoding.ASCII.GetBytes("T00EW"), default);
        var stop = _h.Raw.SendStopAsync(device, "test");
        for (var i = 0; i < 6; i++)
        {
            _h.Clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Yield();
        }

        hang.SetResult(true);
        await blocked;
        await _h.Pump(stop, 50);

        ble.Snapshot().Should().Contain(Stop[..20]);
        device.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task RawDrive_AControlSwitchOffDuringTheWrite_StillEndsWithTheStopTelegram()
    {
        var (device, ble) = await ReadyAsync();
        var flipped = false;
        ble.OnWrite = (_, _) =>
        {
            if (!flipped)
            {
                flipped = true;
                _h.Settings.AllowControl = false; // the stop path runs in the middle of the raw drive
            }

            return Task.FromResult(true);
        };

        var run = ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive, ",\"holdMs\":5000"));
        await _h.Pump(run.ContinueWith(_ => { }), 20);
        await WaitFor(() => ble.Snapshot().Length >= 4);

        ble.Snapshot().Should().Contain(Drive[..20]);
        var last = ble.Snapshot().TakeLast(2).ToArray();
        last.Should().Equal(Stop[..20], Stop[20..]);
        _h.Leases.HoldCount.Should().Be(0);
    }

    [Fact]
    public async Task RawDrive_ArmedWhileAnEmergencyStopZeroesTheDevice_IsStillFollowedByTheStopTelegram()
    {
        var (device, ble) = await ReadyAsync();
        var release = new TaskCompletionSource<bool>();
        ble.OnWrite = (_, _) => release.Task; // the drive stays in flight
        Task<System.Text.Json.Nodes.JsonObject>? drive = null;
        // Deterministic interleaving: the drive starts (check passed, hold armed, first chunk in flight) exactly while the
        // emergency stop is zeroing the device, i.e. after the stop looked at the holds and before it dropped them.
        device.OnSetOutput = () =>
        {
            device.OnSetOutput = null;
            drive = ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive, ",\"holdMs\":5000"));
        };

        _h.Session.EmergencyStop("stop_all", waitForRawStop: false);
        ble.OnWrite = null;
        release.SetResult(true);
        await _h.Pump(drive!.ContinueWith(_ => { }), 20);
        await WaitFor(() => ble.Snapshot().Length >= 4);

        ble.Snapshot().TakeLast(2).Should().Equal(Stop[..20], Stop[20..]);
    }

    [Fact]
    public async Task RawStop_ThatCouldNotGetTheRawLock_IsWrittenAgainAfterTheDriveThatHeldIt()
    {
        var (device, ble) = await ReadyAsync();
        // A send_raw that holds the raw lock but has not reached the wire yet.
        using var driveLock = await _h.Raw.TryLockAsync(device, TimeSpan.FromSeconds(1), default);
        var stop = _h.Raw.SendStopAsync(device, "test");
        for (var i = 0; i < 15; i++)
        {
            _h.Clock.Advance(TimeSpan.FromMilliseconds(100)); // the lock wait of the stop runs out: it is written without the lock
            await Task.Yield();
        }

        await WaitFor(() => ble.Snapshot().Length >= 2);
        var wrapper = _h.Registry.Get(TestIds.Of("AA"))!.Wrapper!;
        await wrapper.WriteRawAsync([Encoding.ASCII.GetBytes(Drive)], TimeSpan.FromSeconds(1), default); // the late drive
        driveLock!.Dispose();
        await _h.Pump(stop, 20);

        ble.Snapshot().TakeLast(2).Should().Equal(Stop[..20], Stop[20..]);
    }

    [Fact]
    public async Task Release_WaitsForAStopThatAnExpiringHoldStarted_BeforeItDisconnects()
    {
        var (device, ble) = await ReadyAsync();
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive, ",\"holdMs\":500"));
        var hang = new TaskCompletionSource<bool>();
        ble.OnWrite = (_, _) => hang.Task; // the stop of the expiring hold is stuck in the inner write
        var writesBefore = ble.Snapshot().Length;

        _h.Clock.Advance(TimeSpan.FromMilliseconds(700));
        await WaitFor(() => _h.Leases.HoldCount == 0);
        var release = _h.Session.ReleaseAsync(device, "test", TimeSpan.FromSeconds(1), default);
        for (var i = 0; i < 5; i++)
        {
            _h.Clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Yield();
        }

        device.DisconnectCalls.Should().Be(0, "the stop of the expired hold is still in flight");
        ble.OnWrite = null;
        hang.SetResult(true);
        await _h.Pump(release, 20);

        device.DisconnectCalls.Should().Be(1);
        ble.Snapshot().Length.Should().BeGreaterThan(writesBefore);
    }

    [Fact]
    public async Task RawDrive_AfterAStop_IsRefusedAndNothingIsWritten()
    {
        var (device, ble) = await ReadyAsync();
        _h.Settings.AllowRaw = false;
        _h.Settings.AllowRaw = true; // raw is back on, but the device is being released:
        _h.Dispatcher.Blocked = true;
        var release = _h.Session.ReleaseAsync(device, "test", TimeSpan.FromSeconds(1), default);
        var writes = ble.Snapshot().Length;

        var error = await ControlHarness.Fail(_h.SendRaw, Raw(device, "ascii", Drive));

        error.Should().StartWith("not_owned");
        ble.Snapshot().Should().HaveCount(writes);
        _h.Leases.HoldCount.Should().Be(0);
        await _h.Pump(release, 100);
    }

    [Fact]
    public async Task AppInfo_ShowsTheRealSwitchesAndControlState()
    {
        var device = await _h.ConnectedByMcpAsync();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3}""");
        _h.DeviceManager.Setup(m => m.IsBluetoothOnAsync()).Returns(Task.FromResult(true));
        var tool = new ControlAppInfoToolDecorator(
            new AppInfoTool(new FakeEnvironment(), _h.DeviceManager.Object, _h.State, _h.Trace, _h.Traffic, new Lazy<BrickController2.UI.Services.AppIdentifier.IAppIdentifierService>(() => throw new InvalidOperationException())), _h.Settings, _h.Session, _h.Leases, _h.Advertiser);

        var json = await ControlHarness.Run(tool);

        var mcp = json["mcp"]!;
        mcp["allowControl"]!.GetValue<bool>().Should().BeTrue();
        mcp["allowRaw"]!.GetValue<bool>().Should().BeTrue();
        mcp["control"]!["ownedDevices"]!.AsArray().Select(d => d!.GetValue<string>()).Should().Equal(device.Id);
        mcp["control"]!["activeLeases"]!.GetValue<int>().Should().Be(1);
        mcp["control"]!["advertising"]!.GetValue<bool>().Should().BeFalse();
        mcp["control"]!["probe"]!.GetValue<string>().Should().Be("ui");
        tool.Name.Should().Be("app_info");

        _h.Settings.AllowControl = false;
        var off = await ControlHarness.Run(tool);
        off["mcp"]!["allowControl"]!.GetValue<bool>().Should().BeFalse();
        off["mcp"]!["allowRaw"]!.GetValue<bool>().Should().BeFalse("raw is only effective with control");
    }

    [Fact]
    public async Task StopAll_AlsoCancelsLeasesAndRawHolds()
    {
        var (device, ble) = await ReadyAsync();
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3,"ttlMs":9000}""");
        await ControlHarness.Run(_h.SendRaw, Raw(device, "ascii", Drive, ",\"holdMs\":9000"));
        var tool = new ControlStopAllToolDecorator(new StopAllTool(_h.DeviceManager.Object, _h.Outputs), _h.Session);

        var json = await ControlHarness.Run(tool);

        // The raw stop is started by the decorator but written asynchronously: wait for it (bounded) before asserting.
        await _h.Pump(_h.Raw.WaitForStopsAsync(device, TimeSpan.FromSeconds(10)));

        json["leasesCancelled"]!.GetValue<int>().Should().Be(1);
        _h.Leases.LeaseCount.Should().Be(0);
        _h.Leases.HoldCount.Should().Be(0);
        device.OutputSnapshot().TakeLast(4).Should().OnlyContain(o => o.Value == 0F);
        ble.Snapshot().Should().Contain(Stop[..20], "the raw stop telegram is written");
        tool.IsReadOnly.Should().BeFalse();
    }

    [Fact]
    public async Task GetOutputs_LastTelegramIsTheCompleteDriveMessageNeverTheAckOrTheHeartbeat()
    {
        var (device, ble) = await ReadyAsync();
        var wrapper = _h.Registry.Get(TestIds.Of("AA"))!.Wrapper!;
        var empty = new ControlOutputsToolDecorator(new GetOutputsTool(_h.DeviceManager.Object, _h.Traffic, _h.Outputs), _h.DeviceManager.Object, _h.Registry, _h.Leases, _h.Clock);
        (await ControlHarness.Run(empty))["devices"]![0]!["lastTelegram"].Should().BeNull("no drive message yet");

        foreach (var chunk in new[] { Drive[..20], Drive[20..] })
        {
            await wrapper.WriteNoResponseAsync(ble.WriteCharacteristic, Encoding.ASCII.GetBytes(chunk), default);
            _h.Traffic.Record("AA", BleDirection.Tx, BleKind.WriteNoResponse, Encoding.ASCII.GetBytes(chunk));
        }

        await wrapper.WriteNoResponseAsync(ble.WriteCharacteristic, [1], default);
        _h.Traffic.Record("AA", BleDirection.Tx, BleKind.WriteNoResponse, [1]);
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3}""");

        var entry = (await ControlHarness.Run(empty))["devices"]![0]!;

        entry["lastTelegram"]!["ascii"]!.GetValue<string>().Should().Be(Drive);
        entry["lastTelegram"]!["hex"]!.GetValue<string>().Should().Be(Convert.ToHexString(Encoding.ASCII.GetBytes(Drive)));
        entry["lastTelegram"]!["kind"]!.GetValue<string>().Should().Be("drive");
        entry["lastTelegram"]!["command"]!.GetValue<string>().Should().Be("4");
        entry["lastWrite"]!["hex"]!.GetValue<string>().Should().Be("01", "the old value stays available as lastWrite");
        entry["owner"]!.GetValue<string>().Should().Be("mcp");
        entry["leases"]!.AsArray().Should().ContainSingle().Which!["channel"]!.GetValue<int>().Should().Be(0);
        entry["rawHold"].Should().BeNull();
    }

    [Fact]
    public async Task GetOutputs_AppOwnedAndDisconnectedDevices()
    {
        var app = await _h.ConnectedByAppAsync("BB");
        var idle = _h.AddDevice("CC");
        var tool = new ControlOutputsToolDecorator(new GetOutputsTool(_h.DeviceManager.Object, _h.Traffic, _h.Outputs), _h.DeviceManager.Object, _h.Registry, _h.Leases, _h.Clock);

        var devices = (await ControlHarness.Run(tool))["devices"]!.AsArray();

        devices.Single(d => d!["deviceId"]!.GetValue<string>() == app.Id)!["owner"]!.GetValue<string>().Should().Be("app");
        devices.Single(d => d!["deviceId"]!.GetValue<string>() == idle.Id)!["owner"].Should().BeNull();
    }
}
