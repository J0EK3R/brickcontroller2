// Tests of get_ui_state and navigate: gate, argument validation, home / back / open, settling and failures.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The navigation tools against a fake page stack (<see cref="FakeNavigator"/>); the MAUI implementation is checked by hand.
/// </summary>
public class ControlNavigateTests : IDisposable
{
    private readonly ControlHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static UiPage Page(string name, bool modal = false, string? deviceId = null)
        => new(name, name + "PageViewModel", modal, 0, DeviceId: deviceId, DeviceIds: deviceId is null ? null : [deviceId]);

    private Task<JsonObject> Nav(string json) => ControlHarness.Run(_h.Navigate, json);

    // Like Nav, but drives the fake clock: opening a page that connects a hub waits for the connect.
    private async Task<JsonObject> NavPumped(string json)
    {
        var task = Nav(json);
        await _h.Pump(task);
        return await task;
    }

    private Task<string> NavFail(string json) => ControlHarness.Fail(_h.Navigate, json);

    private static string[] Names(JsonNode? array) => array!.AsArray().Select(p => p!["page"]!.GetValue<string>()).ToArray();

    // A creation with one profile and one action on the given device.
    private static Creation MakeCreation(int id, string name, string? deviceId = null, params (int Id, string Name)[] profiles)
    {
        var creation = new Creation { Id = id, Name = name };
        foreach (var (profileId, profileName) in profiles.Length == 0 ? [(1, "Default")] : profiles)
        {
            var profile = new ControllerProfile { Id = profileId, Name = profileName };
            if (deviceId is not null)
            {
                var controllerEvent = new ControllerEvent();
                controllerEvent.ControllerActions.Add(new ControllerAction { DeviceId = deviceId });
                profile.ControllerEvents.Add(controllerEvent);
            }

            creation.ControllerProfiles.Add(profile);
        }

        return creation;
    }

    // ---- get_ui_state ----

    [Fact]
    public async Task GetUiState_NeedsNoControl_ListsPagesTopFirst_AndIsReadOnly()
    {
        using var h = new ControlHarness(control: false, raw: false);
        h.Navigator.Push(Page("device", deviceId: "AA"), Page("channel_setup", modal: true, deviceId: "AA"));
        h.Probe.InUse = ["AA"];

        var json = await ControlHarness.Run(h.GetUiState);

        h.GetUiState.IsReadOnly.Should().BeTrue();
        Names(json["pages"]).Should().Equal("channel_setup", "device", "devices");
        json["pages"]![0]!["modal"]!.GetValue<bool>().Should().BeTrue();
        json["pages"]![0]!["deviceId"]!.GetValue<string>().Should().Be("AA");
        json["depth"]!.GetValue<int>().Should().Be(3);
        json["isHome"]!.GetValue<bool>().Should().BeFalse();
        json["topPage"]!.GetValue<string>().Should().Be("channel_setup");
        json["devicesInUse"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("AA");
    }

    [Fact]
    public async Task GetUiState_OnTheStartPage_IsHome_AndAFailingProbeGivesNull()
    {
        _h.Probe.Throws = true;

        var json = await ControlHarness.Run(_h.GetUiState);

        json["isHome"]!.GetValue<bool>().Should().BeTrue();
        json["devicesInUse"].Should().BeNull();
    }

    [Fact]
    public async Task GetUiState_UnreachableUi_IsUiUnavailable_AndExtraArgumentsAreRefused()
    {
        _h.Dispatcher.Unavailable = true;
        (await ControlHarness.Fail(_h.GetUiState, "{}")).Should().StartWith("ui_unavailable");

        _h.Dispatcher.Unavailable = false;
        _h.Navigator.NoWindow = true;
        (await ControlHarness.Fail(_h.GetUiState, "{}")).Should().StartWith("ui_unavailable");

        _h.Navigator.NoWindow = false;
        (await ControlHarness.Fail(_h.GetUiState, """{"x":1}""")).Should().StartWith("ARG:");
    }

    // ---- gate and arguments ----

    [Fact]
    public async Task Navigate_ControlOff_IsRefused_BeforeAnyUiAccess()
    {
        using var h = new ControlHarness(control: false, raw: false);

        (await ControlHarness.Fail(h.Navigate, """{"action":"home"}""")).Should().StartWith("control_disabled");

        h.Dispatcher.Calls.Should().Be(0);
        h.Navigator.Calls.Should().Be(0);
        h.Navigate.IsReadOnly.Should().BeFalse();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"action":"jump"}""")]
    [InlineData("""{"action":"home","bogus":1}""")]
    [InlineData("""{"action":"home","deviceId":"AA"}""")]
    [InlineData("""{"action":"back","page":"settings"}""")]
    [InlineData("""{"action":"home","timeoutMs":5}""")]
    [InlineData("""{"action":"open"}""")]
    [InlineData("""{"action":"open","page":"settings","deviceId":"AA"}""")]
    [InlineData("""{"action":"open","page":"settings","watchMs":0}""")]
    [InlineData("""{"action":"home","watchMs":20000}""")]
    [InlineData("""{"action":"open","page":"device"}""")]
    [InlineData("""{"action":"open","page":"device","deviceId":"AA","channel":1}""")]
    [InlineData("""{"action":"open","page":"channel_setup","deviceId":"AA"}""")]
    [InlineData("""{"action":"open","page":"creation"}""")]
    [InlineData("""{"action":"open","page":"creation","creation":"x","profile":"p"}""")]
    [InlineData("""{"action":"open","page":"player"}""")]
    [InlineData("""{"action":"open","page":"player","creation":true}""")]
    public async Task Navigate_BadArgumentCombinations_AreRefused_WithoutTouchingTheUi(string json)
    {
        var before = _h.Dispatcher.Calls;

        (await NavFail(json)).Should().StartWith("ARG:");

        _h.Dispatcher.Calls.Should().Be(before);
        _h.Navigator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Navigate_UnknownPage_ListsTheAllowedOnes()
    {
        var text = await NavFail("""{"action":"open","page":"editor"}""");

        text.Should().StartWith("unknown_page").And.Contain("channel_setup").And.Contain("player");
        _h.Navigator.Calls.Should().Be(0);
    }

    // ---- home ----

    [Fact]
    public async Task Home_OnTheStartPage_ClosesNothing()
    {
        var json = await Nav("""{"action":"home"}""");

        json["alreadyHome"]!.GetValue<bool>().Should().BeTrue();
        json["closedPages"]!.AsArray().Should().BeEmpty();
        _h.Navigator.Cleanups.Should().BeEmpty();
    }

    [Fact]
    public async Task Home_ClosesEveryPageTopDown_EachCleanupExactlyOnce_AndTheRootStays()
    {
        _h.Navigator.Push(Page("device", deviceId: "AA"), Page("device_settings", deviceId: "AA"), Page("channel_setup", modal: true, deviceId: "AA"));

        var json = await Nav("""{"action":"home"}""");

        Names(json["closedPages"]).Should().Equal("channel_setup", "device_settings", "device");
        json["closedPages"]![0]!["modal"]!.GetValue<bool>().Should().BeTrue();
        _h.Navigator.Cleanups.Should().Equal("channel_setup", "device_settings", "device");
        Names(json["pages"]).Should().Equal("devices");
        json["alreadyHome"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Home_WaitsUntilTheDevicesOfTheClosedPagesAreDisconnected()
    {
        var device = _h.AddDevice("AA", state: DeviceState.Connected);
        _h.Navigator.Push(Page("channel_setup", deviceId: device.Id));

        // The page cleanup is an async void: the disconnect starts at the pop and ends 120 ms later.
        _h.Navigator.OnClosed = _ =>
        {
            device.Force(DeviceState.Disconnecting);
            _h.Clock.CreateTimer(_ => device.Force(DeviceState.Disconnected), null, TimeSpan.FromMilliseconds(120), Timeout.InfiniteTimeSpan);
        };

        var task = Nav("""{"action":"home"}""");
        await _h.Pump(task);
        var json = await task;

        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
        device.DeviceState.Should().Be(DeviceState.Disconnected);
    }

    [Fact]
    public async Task Home_ReportsDevicesThatNeverFinishDisconnecting_AfterTheTimeout()
    {
        var device = _h.AddDevice("AA", state: DeviceState.Connected);
        _h.Navigator.Push(Page("device", deviceId: device.Id));
        _h.Navigator.OnClosed = _ => device.Force(DeviceState.Disconnecting);

        var task = Nav("""{"action":"home","timeoutMs":1000}""");
        await _h.Pump(task);
        var json = await task;

        json["devicesStillBusy"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(device.Id);
        json["elapsedMs"]!.GetValue<long>().Should().BeGreaterThanOrEqualTo(1000);
    }

    [Fact]
    public async Task Home_ReportsAnAppConnectedDeviceThatStaysConnected_AfterTheGracePeriod()
    {
        var device = await _h.ConnectedByAppAsync("BB");
        _h.Navigator.Push(Page("device", deviceId: device.Id));

        var task = Nav("""{"action":"home","watchMs":0}""");
        await _h.Pump(task);
        var json = await task;

        json["devicesStillBusy"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(device.Id);
        json["elapsedMs"]!.GetValue<long>().Should().BeLessThan(3000, "only the short grace applies to a plainly connected device");
    }

    [Fact]
    public async Task Home_ReportsDevicesInUse_AndLeavesAnMcpConnectionAlone()
    {
        var mcp = await _h.ConnectedByMcpAsync("AA");
        _h.Navigator.Push(Page("settings"));
        _h.Probe.InUse = ["ZZ"];

        var json = await Nav("""{"action":"home"}""");

        json["devicesInUse"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("ZZ");
        mcp.DeviceState.Should().Be(DeviceState.Connected);
        mcp.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task Home_NeverWaitsForADeviceThatAStillOpenPageUses()
    {
        var device = await _h.ConnectedByAppAsync("BB");
        _h.Navigator.Stack.Insert(0, Page("device", deviceId: device.Id));
        _h.Navigator.Stack.Insert(0, Page("settings"));

        var json = await Nav("""{"action":"back"}""");

        Names(json["pages"]).Should().Equal("device", "devices");
        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
    }

    // ---- back ----

    [Fact]
    public async Task Back_ClosesOnlyTheTopPage()
    {
        _h.Navigator.Push(Page("device"), Page("device_settings"));

        var json = await Nav("""{"action":"back"}""");

        Names(json["closedPages"]).Should().Equal("device_settings");
        Names(json["pages"]).Should().Equal("device", "devices");
        _h.Navigator.Cleanups.Should().Equal("device_settings");
    }

    [Fact]
    public async Task Back_ReportsWhereTheTimeWent_TheWatchOfADevicePageIsTheWatchWindow()
    {
        var device = _h.AddDevice("AA");
        _h.Navigator.Push(Page("device", deviceId: device.Id));

        var json = await NavPumped("""{"action":"back"}""");

        var phases = json["phasesMs"]!.AsObject();
        phases.Select(p => p.Key).Should().Equal("readMs", "closeMs", "openMs", "settleMs", "watchMs", "probeMs");
        phases["watchMs"]!.GetValue<long>().Should().BeInRange(3000, 3100, "the default watch window of 3 s runs after a page that names a device");
        phases["openMs"]!.GetValue<long>().Should().Be(0, "a close does not open");
        json["elapsedMs"]!.GetValue<long>().Should().BeGreaterThanOrEqualTo(phases["watchMs"]!.GetValue<long>());
    }

    [Fact]
    public async Task Back_OfThePageWithoutDevices_HasNoWatchAndNoSettlePhase()
    {
        _h.Navigator.Push(Page("settings"));

        var json = await Nav("""{"action":"back"}""");

        var phases = json["phasesMs"]!.AsObject();
        phases["watchMs"]!.GetValue<long>().Should().Be(0);
        phases["settleMs"]!.GetValue<long>().Should().Be(0);
        json["elapsedMs"]!.GetValue<long>().Should().Be(0, "with the fake clock nothing passes");
    }

    [Fact]
    public async Task Open_AndHome_AlwaysReportAllSixPhaseKeys()
    {
        var opened = await Nav("""{"action":"open","page":"settings"}""");
        var home = await Nav("""{"action":"home"}""");

        opened["phasesMs"]!.AsObject().Should().ContainKeys("readMs", "closeMs", "openMs", "settleMs", "watchMs", "probeMs");
        home["alreadyHome"]!.GetValue<bool>().Should().BeFalse("the opened page is closed again");
        home["phasesMs"]!.AsObject().Should().HaveCount(6);
    }

    [Fact]
    public async Task Back_OnTheStartPage_ReportsAlreadyHome()
    {
        var json = await Nav("""{"action":"back"}""");

        json["alreadyHome"]!.GetValue<bool>().Should().BeTrue();
        _h.Navigator.Cleanups.Should().BeEmpty();
    }

    // ---- open ----

    [Theory]
    [InlineData("settings", OpenPageKind.Settings)]
    [InlineData("devices", OpenPageKind.Devices)]
    public async Task Open_PagesWithoutParameters_ReachTheNavigator(string page, OpenPageKind kind)
    {
        var json = await Nav($$"""{"action":"open","page":"{{page}}"}""");

        _h.Navigator.Opened.Should().ContainSingle().Which.Kind.Should().Be(kind);
        json["openedPage"]!["page"]!.GetValue<string>().Should().Be(kind.ToString());
        json["alreadyHome"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData("device", OpenPageKind.Device)]
    [InlineData("device_settings", OpenPageKind.DeviceSettings)]
    public async Task Open_DevicePages_ResolveTheDeviceCaseInsensitively(string page, OpenPageKind kind)
    {
        var device = _h.AddDevice("ab");

        await NavPumped($$"""{"action":"open","page":"{{page}}","deviceId":"{{device.Id.ToUpperInvariant()}}"}""");

        var request = _h.Navigator.Opened.Should().ContainSingle().Subject;
        request.Kind.Should().Be(kind);
        request.Device.Should().BeSameAs(device);
    }

    [Theory]
    [InlineData(true, ChannelOutputType.ServoMotor)]
    [InlineData(false, ChannelOutputType.StepperMotor)]
    public async Task Open_ChannelSetup_BuildsTheUnsavedChannelTestAction(bool servo, ChannelOutputType expected)
    {
        var device = _h.AddDevice("AA", channels: 4);
        device.ServoSupported = servo;

        await NavPumped($$"""{"action":"open","page":"channel_setup","deviceId":"{{device.Id}}","channel":2}""");

        var request = _h.Navigator.Opened.Should().ContainSingle().Subject;
        request.Kind.Should().Be(OpenPageKind.ChannelSetup);
        request.Device.Should().BeSameAs(device);
        request.Action!.DeviceId.Should().Be(device.Id);
        request.Action.Channel.Should().Be(2);
        request.Action.MaxServoAngle.Should().Be(ControllerDefaults.DEFAULT_MAX_SERVO_ANGLE);
        request.Action.ServoBaseAngle.Should().Be(ControllerDefaults.DEFAULT_SERVO_BASE_ANGLE);
        request.Action.StepperAngle.Should().Be(ControllerDefaults.DEFAULT_STEPPER_ANGLE);
        request.Action.ChannelOutputType.Should().Be(expected);
    }

    [Theory]
    [InlineData("""7""")]
    [InlineData("\"my car\"")]
    [InlineData("\"MY CAR\"")]
    public async Task Open_Creation_ResolvesByIdOrCaseInsensitiveName(string creationJson)
    {
        _h.CreationList.Add(MakeCreation(3, "other"));
        _h.CreationList.Add(MakeCreation(7, "My Car"));

        await Nav($$"""{"action":"open","page":"creation","creation":{{creationJson}}}""");

        _h.Navigator.Opened.Should().ContainSingle().Which.Creation!.Id.Should().Be(7);
    }

    [Fact]
    public async Task Open_Player_DefaultsToTheFirstProfile_AndResolvesAGivenProfile()
    {
        _h.CreationList.Add(MakeCreation(7, "My Car", null, (10, "Drive"), (11, "Crane")));

        await Nav("""{"action":"open","page":"player","creation":"my car"}""");
        await Nav("""{"action":"open","page":"player","creation":7,"profile":"crane"}""");
        await Nav("""{"action":"open","page":"player","creation":7,"profile":10}""");

        _h.Navigator.Opened.Select(o => o.Kind).Should().OnlyContain(k => k == OpenPageKind.Player);
        _h.Navigator.Opened.Select(o => o.Profile?.Id).Should().Equal(null, 11, 10);
    }

    [Fact]
    public async Task Open_Answer_ListsTheOpenedPageAndTheStackAfterwards()
    {
        _h.AddDevice("AA");

        var json = await Nav("""{"action":"open","page":"settings"}""");

        Names(json["pages"]).Should().Equal("Settings", "devices");
        json["closedPages"]!.AsArray().Should().BeEmpty();
        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
    }

    // ---- open: refusals (nothing may reach the navigator) ----

    [Theory]
    [InlineData("""{"action":"open","page":"device","deviceId":"nope"}""", "unknown_device")]
    [InlineData("""{"action":"open","page":"device_settings","deviceId":"nope"}""", "unknown_device")]
    [InlineData("""{"action":"open","page":"channel_setup","deviceId":"nope","channel":0}""", "unknown_device")]
    [InlineData("""{"action":"open","page":"creation","creation":"nope"}""", "unknown_creation")]
    [InlineData("""{"action":"open","page":"creation","creation":99}""", "unknown_creation")]
    [InlineData("""{"action":"open","page":"player","creation":"nope"}""", "unknown_creation")]
    [InlineData("""{"action":"open","page":"creation","creation":"twin"}""", "ambiguous")]
    [InlineData("""{"action":"open","page":"player","creation":1,"profile":"nope"}""", "unknown_profile")]
    [InlineData("""{"action":"open","page":"player","creation":1,"profile":"same"}""", "ambiguous")]
    [InlineData("""{"action":"open","page":"player","creation":2}""", "unknown_profile")]
    public async Task Open_UnknownOrAmbiguousIds_AreRefused(string json, string code)
    {
        _h.AddDevice("AA");
        _h.CreationList.Add(MakeCreation(1, "twin", null, (1, "same"), (2, "same")));
        _h.CreationList.Add(MakeCreation(5, "twin"));
        var empty = new Creation { Id = 2, Name = "empty" };
        _h.CreationList.Add(empty);

        (await NavFail(json)).Should().StartWith(code);

        _h.Navigator.Opened.Should().BeEmpty();
        _h.Navigator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Open_ChannelOutOfRange_IsAnArgumentError()
    {
        var device = _h.AddDevice("AA", channels: 4);

        (await NavFail($$"""{"action":"open","page":"channel_setup","deviceId":"{{device.Id}}","channel":4}""")).Should().StartWith("ARG:").And.Contain("4 channels");

        _h.Navigator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Open_PagesThatConnectAnMcpOwnedDevice_AreRefused()
    {
        var device = await _h.ConnectedByMcpAsync("AA");
        _h.CreationList.Add(MakeCreation(1, "uses it", device.Id));

        (await NavFail($$"""{"action":"open","page":"device","deviceId":"{{device.Id}}"}""")).Should().StartWith("device_owned_by_mcp").And.Contain("disconnect_device");
        (await NavFail($$"""{"action":"open","page":"channel_setup","deviceId":"{{device.Id}}","channel":0}""")).Should().StartWith("device_owned_by_mcp");
        (await NavFail("""{"action":"open","page":"player","creation":1}""")).Should().StartWith("device_owned_by_mcp");

        _h.Navigator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Open_PagesThatDoNotConnect_AreAllowedForAnMcpOwnedDevice()
    {
        var device = await _h.ConnectedByMcpAsync("AA");
        _h.CreationList.Add(MakeCreation(1, "uses it", device.Id));

        await Nav($$"""{"action":"open","page":"device_settings","deviceId":"{{device.Id}}"}""");
        await Nav("""{"action":"open","page":"creation","creation":1}""");

        _h.Navigator.Opened.Select(o => o.Kind).Should().Equal(OpenPageKind.DeviceSettings, OpenPageKind.Creation);
    }

    // ---- failures ----

    [Fact]
    public async Task UnreachableUi_IsUiUnavailable_ForEveryAction()
    {
        _h.Dispatcher.Unavailable = true;
        _h.AddDevice("AA");

        (await NavFail("""{"action":"home"}""")).Should().StartWith("ui_unavailable");
        (await NavFail("""{"action":"back"}""")).Should().StartWith("ui_unavailable");
        (await NavFail("""{"action":"open","page":"settings"}""")).Should().StartWith("ui_unavailable");

        _h.Navigator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task NoWindowPage_IsUiUnavailable()
    {
        _h.Navigator.NoWindow = true;

        (await NavFail("""{"action":"home"}""")).Should().StartWith("ui_unavailable");
    }

    [Fact]
    public async Task Home_WhenAPopFails_ReportsTheAlreadyClosedPages()
    {
        _h.Navigator.Push(Page("device"), Page("device_settings"), Page("channel_setup"));
        _h.Navigator.ThrowOnPop = 2;

        var text = await NavFail("""{"action":"home"}""");

        text.Should().StartWith("navigation_failed").And.Contain("pop failed").And.Contain("[channel_setup]");
        _h.Navigator.Cleanups.Should().Equal("channel_setup");
        Messages().Should().Contain(m => m.Contains("navigate home failed") && m.Contains("channel_setup"));
    }

    [Fact]
    public async Task Open_WhenThePageConstructionFails_IsNavigationFailed()
    {
        _h.Navigator.ThrowOnOpen = new ArgumentException("No parameter for key 'device'.");

        var text = await NavFail("""{"action":"open","page":"settings"}""");

        text.Should().StartWith("navigation_failed").And.Contain("No parameter for key");
    }

    // ---- navigation_busy ----

    [Theory]
    [InlineData("""{"action":"home"}""", DeviceState.Connecting)]
    [InlineData("""{"action":"back"}""", DeviceState.Disconnecting)]
    [InlineData("""{"action":"open","page":"settings"}""", DeviceState.Connecting)]
    public async Task Navigate_WhileADeviceOfAnOpenPageIsTransitioning_IsRefused_AndChangesNothing(string json, DeviceState state)
    {
        var device = _h.AddDevice("AA", state: state);
        _h.Navigator.Push(Page("channel_setup", deviceId: device.Id));

        var text = await NavFail(json);

        text.Should().StartWith("navigation_busy").And.Contain(device.Id);
        _h.Navigator.Cleanups.Should().BeEmpty();
        _h.Navigator.Opened.Should().BeEmpty();
        _h.Navigator.Stack.Should().HaveCount(2);
    }

    [Fact]
    public async Task Navigate_IgnoresTransitionsOfDevicesNoOpenPageUses_AndOfMcpOwnedOnes()
    {
        _h.AddDevice("ZZ", state: DeviceState.Connecting);
        var mcp = await _h.ConnectedByMcpAsync("AA");
        mcp.Force(DeviceState.Disconnecting);
        _h.Navigator.Push(Page("channel_setup", deviceId: mcp.Id));

        var json = await NavPumped("""{"action":"home","watchMs":0}""");

        Names(json["closedPages"]).Should().Equal("channel_setup");
    }

    // ---- open waits for the connect ----

    [Fact]
    public async Task Open_ChannelSetup_WaitsUntilTheHubIsConnected()
    {
        var device = _h.AddDevice("AA");
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connecting), null, TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connected), null, TimeSpan.FromMilliseconds(2500), Timeout.InfiniteTimeSpan);

        var task = Nav($$"""{"action":"open","page":"channel_setup","deviceId":"{{device.Id}}","channel":0}""");
        await _h.Pump(task);
        var json = await task;

        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
        json["elapsedMs"]!.GetValue<long>().Should().BeGreaterThanOrEqualTo(2500);
        device.DeviceState.Should().Be(DeviceState.Connected);
    }

    [Fact]
    public async Task Open_Device_KeepsWaitingThroughATransientDisconnected_AndALateStart()
    {
        var device = _h.AddDevice("AA");

        // The page starts connecting 3 s late; the hub retries internally (Connecting -> Disconnected -> Connecting).
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connecting), null, TimeSpan.FromMilliseconds(3000), Timeout.InfiniteTimeSpan);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Disconnected), null, TimeSpan.FromMilliseconds(4000), Timeout.InfiniteTimeSpan);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connecting), null, TimeSpan.FromMilliseconds(4500), Timeout.InfiniteTimeSpan);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connected), null, TimeSpan.FromMilliseconds(7000), Timeout.InfiniteTimeSpan);

        var json = await NavPumped($$"""{"action":"open","page":"device","deviceId":"{{device.Id}}"}""");

        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
        json["elapsedMs"]!.GetValue<long>().Should().BeGreaterThanOrEqualTo(7000);
    }

    [Fact]
    public async Task Open_Device_ConnectedThroughout_ReturnsAfterTheStableWindow()
    {
        var device = _h.AddDevice("AA", state: DeviceState.Connected);

        var json = await NavPumped($$"""{"action":"open","page":"device","deviceId":"{{device.Id}}"}""");

        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
        json["elapsedMs"]!.GetValue<long>().Should().BeInRange(2000, 2500);
    }

    [Fact]
    public async Task Open_Device_ConnectedAtFirstButDisconnectedByThePageBelow_WaitsForTheSecondConnectAndTheWindow()
    {
        var device = _h.AddDevice("AA", state: DeviceState.Connected);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Disconnecting), null, TimeSpan.FromMilliseconds(1200), Timeout.InfiniteTimeSpan);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Disconnected), null, TimeSpan.FromMilliseconds(1800), Timeout.InfiniteTimeSpan);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connecting), null, TimeSpan.FromMilliseconds(2500), Timeout.InfiniteTimeSpan);
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connected), null, TimeSpan.FromMilliseconds(5000), Timeout.InfiniteTimeSpan);

        var json = await NavPumped($$"""{"action":"open","page":"device","deviceId":"{{device.Id}}"}""");

        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
        json["elapsedMs"]!.GetValue<long>().Should().BeInRange(7000, 7500);
    }

    [Fact]
    public async Task Open_Device_ReturnsWhenTheOpenedPageClosedItself()
    {
        var device = _h.AddDevice("AA");
        _h.Clock.CreateTimer(_ => _h.Navigator.Stack.RemoveAt(0), null, TimeSpan.FromMilliseconds(1000), Timeout.InfiniteTimeSpan);

        var json = await NavPumped($$"""{"action":"open","page":"device","deviceId":"{{device.Id}}"}""");

        json["devicesStillBusy"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(device.Id);
        json["elapsedMs"]!.GetValue<long>().Should().BeInRange(1000, 2000);
    }

    [Fact]
    public async Task Open_Player_ReportsDevicesThatStillConnectAtTheTimeout()
    {
        var device = _h.AddDevice("AA");
        _h.CreationList.Add(MakeCreation(1, "car", device.Id));
        _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connecting), null, TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);

        var task = Nav("""{"action":"open","page":"player","creation":1,"timeoutMs":1000}""");
        await _h.Pump(task);
        var json = await task;

        json["devicesStillBusy"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(device.Id);
        json["elapsedMs"]!.GetValue<long>().Should().BeInRange(1000, 1500);
    }

    [Fact]
    public async Task Open_DeviceSettings_DoesNotWaitForAConnect()
    {
        var device = _h.AddDevice("AA");

        // No Pump: a wait on the fake clock would never end.
        var json = await Nav($$"""{"action":"open","page":"device_settings","deviceId":"{{device.Id}}"}""");

        json["devicesStillBusy"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Open_Device_ThatNeverConnects_ReportsItBusyAtTheTimeout()
    {
        var device = _h.AddDevice("AA");

        var json = await NavPumped($$"""{"action":"open","page":"device","deviceId":"{{device.Id}}","timeoutMs":2000}""");

        json["devicesStillBusy"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(device.Id);
        json["elapsedMs"]!.GetValue<long>().Should().BeInRange(2000, 2500);
    }

    // ---- orphaned connections after home / back ----

    // A closed page's loop: the device disconnects at the pop and the dead view model reconnects it later.
    private ControlTestDevice ArrangeReconnectingPage(int reconnectAfterMs = 1500)
    {
        var device = _h.AddDevice("AA", state: DeviceState.Connected);
        _h.Navigator.Push(Page("channel_setup", deviceId: device.Id));
        _h.Navigator.OnClosed = _ =>
        {
            device.Force(DeviceState.Disconnected);
            _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connecting), null, TimeSpan.FromMilliseconds(reconnectAfterMs), Timeout.InfiniteTimeSpan);
            _h.Clock.CreateTimer(_ => device.Force(DeviceState.Connected), null, TimeSpan.FromMilliseconds(reconnectAfterMs + 2000), Timeout.InfiniteTimeSpan);
        };
        return device;
    }

    [Fact]
    public async Task Home_ReportsADeviceThatTheAppReconnectsWithoutAnOpenPage_AsOrphaned()
    {
        var device = ArrangeReconnectingPage();

        var task = Nav("""{"action":"home"}""");
        await _h.Pump(task);
        var json = await task;

        json["orphanedDevices"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(device.Id);
        json["orphanedHint"]!.GetValue<string>().Should().Contain("restart the app");
        Messages().Should().Contain(m => m.Contains("orphaned") && m.Contains(device.Id));
    }

    [Fact]
    public async Task Home_WithoutAReconnect_ReportsNoOrphans_AndNoHint()
    {
        var device = _h.AddDevice("AA", state: DeviceState.Connected);
        _h.Navigator.Push(Page("channel_setup", deviceId: device.Id));
        _h.Navigator.OnClosed = _ => device.Force(DeviceState.Disconnected);

        var task = Nav("""{"action":"home"}""");
        await _h.Pump(task);
        var json = await task;

        json["orphanedDevices"]!.AsArray().Should().BeEmpty();
        json.ContainsKey("orphanedHint").Should().BeFalse();
    }

    [Fact]
    public async Task Home_DoesNotReportAReconnectOfADeviceThatAnotherPageUses()
    {
        var device = ArrangeReconnectingPage();
        _h.Probe.InUse = [device.Id];

        var task = Nav("""{"action":"home"}""");
        await _h.Pump(task);
        var json = await task;

        json["orphanedDevices"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Back_DoesNotReportADeviceOfAPageThatStaysOpen()
    {
        var device = ArrangeReconnectingPage();
        _h.Navigator.Stack.Insert(1, Page("device", deviceId: device.Id));

        var task = Nav("""{"action":"back"}""");
        await _h.Pump(task);
        var json = await task;

        json["orphanedDevices"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Home_DoesNotReportAnMcpOwnedConnection()
    {
        var device = await _h.ConnectedByMcpAsync("AA");
        _h.Navigator.Push(Page("device", deviceId: device.Id));

        var task = Nav("""{"action":"home"}""");
        await _h.Pump(task);
        var json = await task;

        json["orphanedDevices"]!.AsArray().Should().BeEmpty();
        device.DeviceState.Should().Be(DeviceState.Connected);
    }

    [Fact]
    public async Task Home_WatchMsZero_DoesNotWatch()
    {
        ArrangeReconnectingPage();

        // No Pump: any wait on the fake clock would hang the test.
        var json = await Nav("""{"action":"home","watchMs":0}""");

        json["orphanedDevices"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Home_WatchIsBoundedByTimeoutMs()
    {
        var device = _h.AddDevice("AA", state: DeviceState.Connected);
        _h.Navigator.Push(Page("channel_setup", deviceId: device.Id));
        _h.Navigator.OnClosed = _ => device.Force(DeviceState.Disconnected);

        var task = Nav("""{"action":"home","timeoutMs":1000,"watchMs":10000}""");
        await _h.Pump(task);
        var json = await task;

        json["elapsedMs"]!.GetValue<long>().Should().BeLessThan(1300);
    }

    // ---- audit and registration ----

    private string[] Messages() => _h.Trace.Entries.ReadSince(0, 500, null).Entries.Select(e => e.Item.Message).ToArray();

    [Fact]
    public async Task Navigate_WritesAuditLines_ForEachAction()
    {
        var device = _h.AddDevice("AA");
        _h.Navigator.Push(Page("device"));

        await Nav("""{"action":"home"}""");
        await NavPumped($$"""{"action":"open","page":"device","deviceId":"{{device.Id}}"}""");

        Messages().Should().Contain(m => m.StartsWith("navigate home: closed [device]"));
        Messages().Should().Contain(m => m.StartsWith("navigate open Device") && m.Contains($"deviceId={device.Id}"));
    }

    [Fact]
    public async Task ControlOff_RefusalIsAudited()
    {
        using var h = new ControlHarness(control: false, raw: false);

        await ControlHarness.Fail(h.Navigate, """{"action":"home"}""");

        h.Trace.Entries.ReadSince(0, 50, null).Entries.Select(e => e.Item.Message).Should().Contain(m => m.Contains("allow control is off"));
    }

    [Fact]
    public void Schemas_ListTheActionAndPageValues()
    {
        var schema = _h.Navigate.CreateInputSchema();

        schema["properties"]!["action"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("home", "back", "open");
        schema["properties"]!["page"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).Should()
            .Equal("settings", "devices", "device", "device_settings", "channel_setup", "creation", "player");
        schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("action");
        schema["properties"]!.AsObject().Select(p => p.Key).Should().Contain(["timeoutMs", "watchMs"]);
        _h.GetUiState.CreateInputSchema()["properties"]!.AsObject().Should().BeEmpty();
    }
}
