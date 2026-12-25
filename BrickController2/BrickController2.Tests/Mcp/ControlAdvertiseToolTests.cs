// Tests of the MCP tool advertise_raw on the fake BLE stack (fake clock, recording fake advertiser).
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Gate, argument handling, lease, stop paths and errors of <c>advertise_raw</c>.
/// </summary>
public class ControlAdvertiseToolTests : IDisposable
{
    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    private Task<JsonObject> Advertise(string json) => ControlHarness.Run(_h.AdvertiseRaw, json);

    private static string Json(string hex = "AABB", string extra = "") => $$"""{"manufacturerId":2000,"hex":"{{hex}}"{{extra}}}""";

    private static async Task WaitFor(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Yield();
        }

        condition().Should().BeTrue();
    }

    private async Task WaitIdle() => await WaitFor(() => !_h.Advertiser.IsActive);

    private FakeAdvertiser Only() => _h.Ble.Advertisers.Should().ContainSingle().Subject;

    private bool Audited(string text) => _h.Trace.Entries.ReadSince(0, 500).Entries.Any(e => e.Item.Message.Contains(text));

    [Fact]
    public async Task ControlOff_IsRefused_AndNothingStarts()
    {
        _h.Settings.AllowControl = false;
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json())).Should().StartWith("control_disabled");
        _h.Ble.Advertisers.Should().BeEmpty();
    }

    [Fact]
    public async Task RawOff_IsRefused_AndNothingStarts()
    {
        _h.Settings.AllowRaw = false;
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json())).Should().StartWith("raw_disabled");
        _h.Ble.Advertisers.Should().BeEmpty();
    }

    [Fact]
    public async Task ServerNotRunning_IsRefusedAsControlDisabled()
    {
        _h.Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json())).Should().StartWith("control_disabled");
        _h.Ble.Advertisers.Should().BeEmpty();
    }

    [Fact]
    public async Task HappyPath_StartsWithDefaults_AnswersAndEndsByItself()
    {
        var json = await Advertise(Json("aa bb:0xCC"));

        var fake = Only();
        fake.Calls.Should().Equal("start Min Max 07D0 AABBCC");
        json["manufacturerId"]!.GetValue<int>().Should().Be(2000);
        json["hex"]!.GetValue<string>().Should().Be("AABBCC");
        json["length"]!.GetValue<int>().Should().Be(3);
        json["interval"]!.GetValue<string>().Should().Be("Min");
        json["txPower"]!.GetValue<string>().Should().Be("Max");
        json["durationMs"]!.GetValue<int>().Should().Be(1000);
        json["stopHex"].Should().BeNull();
        json["stopMs"].Should().BeNull();
        json["expiresAt"]!.GetValue<string>().Should().Be("2026-12-17T12:00:01.000Z");
        json["trafficCursor"]!.GetValue<long>().Should().BeGreaterThanOrEqualTo(0);
        json["note"]!.GetValue<string>().Should().Contain("scanner");
        _h.Advertiser.IsActive.Should().BeTrue();

        _h.Clock.Advance(TimeSpan.FromMilliseconds(999));
        _h.Advertiser.IsActive.Should().BeTrue();
        _h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await WaitIdle();

        fake.Calls.Should().Equal("start Min Max 07D0 AABBCC", "stop", "dispose");
        Audited("advertise start mfr=0x07D0 len=3").Should().BeTrue();
        Audited("advertise stop reason=timer").Should().BeTrue();
    }

    [Fact]
    public async Task Options_AreForwardedCaseInsensitively()
    {
        await Advertise(Json(extra: ""","durationMs":100,"interval":"high","txPower":"UltraLow" """));

        Only().Calls.Should().Contain("start High UltraLow 07D0 AABB");
        _h.Clock.Advance(TimeSpan.FromMilliseconds(100));
        await WaitIdle();
    }

    [Fact]
    public async Task StopHex_IsAdvertisedAfterTheDurationAndThenStopped()
    {
        var json = await Advertise(Json(extra: ""","durationMs":200,"stopHex":"00 00","stopMs":300"""));

        json["stopHex"]!.GetValue<string>().Should().Be("0000");
        json["stopMs"]!.GetValue<int>().Should().Be(300);
        json["expiresAt"]!.GetValue<string>().Should().Be("2026-12-17T12:00:00.500Z");
        _h.Clock.Advance(TimeSpan.FromMilliseconds(200));
        await WaitFor(() => Only().Calls.Contains("update 07D0 0000"));
        Only().Calls.Should().NotContain("stop");
        _h.Clock.Advance(TimeSpan.FromMilliseconds(300));
        await WaitIdle();

        Only().Calls.Should().Equal("start Min Max 07D0 AABB", "update 07D0 0000", "stop", "dispose");
    }

    [Theory]
    [InlineData("""{"hex":"AA"}""")]
    [InlineData("""{"manufacturerId":1}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","bogus":1}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AAB"}""")]
    [InlineData("""{"manufacturerId":1,"hex":"ZZ"}""")]
    [InlineData("""{"manufacturerId":65536,"hex":"AA"}""")]
    [InlineData("""{"manufacturerId":-1,"hex":"AA"}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","durationMs":99}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","durationMs":10001}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","interval":"Fast"}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","interval":1}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","txPower":"3"}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","stopMs":500}""")]
    [InlineData("""{"manufacturerId":1,"hex":"AA","stopHex":"00","stopMs":99}""")]
    public async Task BadArguments_AreRejected_AndNothingStarts(string json)
    {
        var error = await ControlHarness.Fail(_h.AdvertiseRaw, json);

        error.Should().Match(e => e.StartsWith("ARG:") || e.StartsWith("malformed_telegram"));
        _h.Ble.Advertisers.Should().BeEmpty();
        _h.Advertiser.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Payload_Limit_Is24Bytes()
    {
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json(new string('A', 50)))).Should().StartWith("payload_too_large");
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json("AA", $""","stopHex":"{new string('B', 50)}" """))).Should().StartWith("payload_too_large");
        _h.Ble.Advertisers.Should().BeEmpty();

        var json = await Advertise(Json(new string('A', 48)));
        json["length"]!.GetValue<int>().Should().Be(24);
        _h.Advertiser.Terminate("test");
        await WaitIdle();
    }

    [Fact]
    public async Task SecondCall_WhileRunning_IsBusy_AndWorksAfterExpiry()
    {
        await Advertise(Json());

        (await ControlHarness.Fail(_h.AdvertiseRaw, Json("CC"))).Should().StartWith("advertise_busy");
        _h.Ble.Advertisers.Should().HaveCount(1);

        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        await WaitIdle();
        await Advertise(Json("CC"));
        _h.Ble.Advertisers.Should().HaveCount(2);
        _h.Advertiser.Terminate("test");
        await WaitIdle();
    }

    [Fact]
    public async Task Unsupported_PlatformFlagOrMissingAdvertiser()
    {
        _h.Ble.AdvertisingSupported = false;
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json())).Should().StartWith("advertise_unsupported");
        _h.Ble.AdvertisingSupported = true;
        _h.Ble.NoAdvertiser = true;
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json())).Should().StartWith("advertise_unsupported");
        _h.Advertiser.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task BluetoothOff_IsAdvertiseFailed()
    {
        _h.Ble.BluetoothOn = false;
        (await ControlHarness.Fail(_h.AdvertiseRaw, Json())).Should().StartWith("advertise_failed");
        _h.Advertiser.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task StartThrows_IsAdvertiseFailed_DeviceDisposed_NothingLeft()
    {
        _h.Ble.FailNextStart = new InvalidOperationException("boom");

        (await ControlHarness.Fail(_h.AdvertiseRaw, Json())).Should().StartWith("advertise_failed").And.Contain("boom");

        Only().Calls.Should().EndWith("dispose");
        _h.Advertiser.IsActive.Should().BeFalse();
        _h.Clock.ActiveTimers.Should().Be(0);
        Audited("advertise failed").Should().BeTrue();
        await Advertise(Json());
        _h.Advertiser.Terminate("test");
        await WaitIdle();
    }

    [Theory]
    [InlineData("stop_all")]
    [InlineData("emergency")]
    [InlineData("control-off")]
    [InlineData("raw-off")]
    [InlineData("server-stop")]
    [InlineData("sleep")]
    [InlineData("dispose")]
    public async Task StopTriggers_EndTheAdvertisement(string trigger)
    {
        await Advertise(Json());

        switch (trigger)
        {
            case "stop_all":
                var stopAll = new ControlStopAllToolDecorator(new FakeStopAll(), _h.Session);
                var json = await ControlHarness.Run(stopAll);
                json["leasesCancelled"]!.GetValue<int>().Should().Be(1);
                break;
            case "emergency":
                _h.Session.EmergencyStop("test").Should().Be(1);
                break;
            case "control-off":
                _h.Settings.AllowControl = false;
                break;
            case "raw-off":
                _h.Settings.AllowRaw = false;
                break;
            case "server-stop":
                _h.Server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));
                _h.Server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
                break;
            case "sleep":
                _h.Background.Sleep();
                break;
            default:
                _h.Session.Dispose();
                break;
        }

        await WaitIdle();
        Only().Calls.Should().Equal("start Min Max 07D0 AABB", "stop", "dispose");
    }

    [Theory]
    [InlineData("stop_all")]
    [InlineData("raw-off")]
    [InlineData("control-off")]
    public async Task EarlyEnd_WithStopHex_SendsTheStopDataFirst(string trigger)
    {
        await Advertise(Json(extra: ""","stopHex":"0000","stopMs":400"""));

        if (trigger == "stop_all")
        {
            _h.Session.EmergencyStop("stop_all");
        }
        else if (trigger == "raw-off")
        {
            _h.Settings.AllowRaw = false;
        }
        else
        {
            _h.Settings.AllowControl = false;
        }

        await WaitFor(() => Only().Calls.Contains("update 07D0 0000"));
        _h.Advertiser.IsActive.Should().BeTrue("the stop data is on air for stopMs");
        Only().Calls.Should().NotContain("stop");
        _h.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WaitIdle();

        Only().Calls.Should().Equal("start Min Max 07D0 AABB", "update 07D0 0000", "stop", "dispose");
    }

    [Fact]
    public async Task Dispose_SkipsTheStopData_AndDoesNotWait()
    {
        await Advertise(Json(extra: ""","stopHex":"0000","stopMs":5000"""));

        _h.Advertiser.Dispose();
        await WaitIdle();

        Only().Calls.Should().Equal("start Min Max 07D0 AABB", "stop", "dispose");
    }

    [Fact]
    public async Task RateLimit_SixthCallInASecond_IsRateLimited()
    {
        for (var i = 0; i < 5; i++)
        {
            await Advertise(Json());
            _h.Advertiser.Terminate("test");
            await WaitIdle();
        }

        var error = await ControlHarness.Fail(_h.AdvertiseRaw, Json());

        error.Should().StartWith("rate_limited").And.Contain("retryAfterMs=");
        _h.Ble.Advertisers.Should().HaveCount(5);
    }

    [Fact]
    public async Task AppInfo_ShowsAdvertisingFlag()
    {
        _h.Advertiser.IsActive.Should().BeFalse();
        await Advertise(Json());
        _h.Advertiser.IsActive.Should().BeTrue();
        _h.Advertiser.Remaining.Should().BeGreaterThan(TimeSpan.Zero);
        _h.Advertiser.Terminate("test");
        await WaitIdle();
    }

    [Fact]
    public void Schema_AndVersion()
    {
        var schema = _h.AdvertiseRaw.CreateInputSchema();

        schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).Should().BeEquivalentTo("manufacturerId", "hex");
        schema["properties"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("manufacturerId", "hex", "durationMs", "interval", "txPower", "stopHex", "stopMs");
        _h.AdvertiseRaw.Name.Should().Be("advertise_raw");
        McpServerVersion.Current.Should().Be("1.10.1");
    }

    private sealed class FakeStopAll : IMcpTool
    {
        public string Name => "stop_all";
        public string Description => "";
        public bool IsReadOnly => false;
        public bool IsAudited => false;
        public JsonObject CreateInputSchema() => new();
        public Task<JsonObject> ExecuteAsync(ToolArguments arguments, System.Threading.CancellationToken cancellationToken) => Task.FromResult(new JsonObject());
    }
}
