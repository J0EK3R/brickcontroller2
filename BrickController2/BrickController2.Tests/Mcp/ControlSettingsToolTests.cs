// Tests of set_device_settings and the get_device decorator.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// <c>set_device_settings</c>: validation, all-or-nothing, state rules, rollback and the exact restore.
/// </summary>
public class ControlSettingsToolTests : IDisposable
{
    private readonly ControlHarness _h = new();
    private readonly Mock<IDeviceRepository> _repo = new();
    private readonly List<string> _saved = [];

    public ControlSettingsToolTests()
    {
        // Remembers what the core persisted (value texts at the time of the call).
        _repo.Setup(r => r.UpdateDeviceAsync(It.IsAny<DeviceType>(), It.IsAny<string>(), It.IsAny<IEnumerable<NamedSetting>>()))
            .Returns<DeviceType, string, IEnumerable<NamedSetting>>((_, _, s) =>
            {
                lock (_saved)
                {
                    _saved.Add(string.Join(";", s.Select(x => $"{x.Name}={SettingCodec.ToDisplay(x.Value)}")));
                }

                return Task.CompletedTask;
            });
    }

    public void Dispose() => _h.Dispose();

    private ControlTestDevice Disconnected(string address = "AA") => _h.AddDevice(address, withSettings: true, repository: _repo.Object);

    private static string Req(Device device, string settings) => $$"""{"deviceId":"{{device.Id}}","settings":{{settings}}}""";

    private static object Value(Device device, string name) => device.CurrentSettings.First(s => s.Name == name).Value;

    private Task<JsonObject> Set(Device device, string settings) => ControlHarness.Run(_h.SetSettings, Req(device, settings));

    [Fact]
    public async Task ControlOff_IsRefused()
    {
        using var h = new ControlHarness(control: false, raw: false);
        var device = h.AddDevice(withSettings: true);

        (await ControlHarness.Fail(h.SetSettings, Req(device, """{"TestFactor":2}"""))).Should().StartWith("control_disabled");
        _h.SetSettings.IsReadOnly.Should().BeFalse();
    }

    [Fact]
    public async Task UnknownDevice_AndDeviceWithoutSettings_AreRefused()
    {
        (await ControlHarness.Fail(_h.SetSettings, """{"deviceId":"nope","settings":{"a":1}}""")).Should().StartWith("unknown_device");

        var plain = _h.AddDevice("BB");
        (await ControlHarness.Fail(_h.SetSettings, Req(plain, """{"a":1}"""))).Should().StartWith("unsupported");
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"Nope":1}""")]
    [InlineData("""{"testmovespeed":1}""")]
    public async Task BadSettingsObject_IsAnArgumentError(string settings)
    {
        var device = Disconnected();

        (await ControlHarness.Fail(_h.SetSettings, Req(device, settings))).Should().StartWith("ARG:");
        _saved.Should().BeEmpty();
    }

    [Fact]
    public async Task OneInvalidEntry_ChangesAndPersistsNothing()
    {
        var device = Disconnected();

        var text = await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":2,"TestMoveSpeed":101}"""));

        text.Should().StartWith("ARG:").And.Contain("TestMoveSpeed");
        _saved.Should().BeEmpty();
        Value(device, ControlTestDevice.Factor).Should().Be(1.5);
        Value(device, ControlTestDevice.MoveSpeed).Should().Be(new Percent(62.5f));
    }

    [Fact]
    public async Task ValidChange_IsPersistedOnceWithAllChangedSettings_AndAnswersOldAndNew()
    {
        var device = Disconnected();

        var json = await Set(device, """{"TestMoveSpeed":30,"TestMode":"fast","TestStallProtection":false}""");

        _saved.Should().ContainSingle();
        _saved[0].Should().Contain("TestMoveSpeed=30%").And.Contain("TestMode=Fast").And.Contain("TestStallProtection=false");
        json["changed"]!.GetValue<bool>().Should().BeTrue();
        json["applied"]!.GetValue<string>().Should().Be("next_connect");
        var speed = json["settings"]!.AsArray().First(s => s!["name"]!.GetValue<string>() == "TestMoveSpeed")!;
        speed["old"]!.GetValue<double>().Should().Be(62.5);
        speed["new"]!.GetValue<double>().Should().Be(30);
        speed["oldDisplay"]!.GetValue<string>().Should().Be("63%");
        speed["kind"]!.GetValue<string>().Should().Be("percent");
        Value(device, ControlTestDevice.Mode).Should().Be(TestMode.Fast);
    }

    [Fact]
    public async Task RestoringWithTheReturnedOld_GivesTheBitIdenticalFloat()
    {
        var device = Disconnected();
        var original = (Percent)Value(device, ControlTestDevice.MoveSpeed);

        var first = await Set(device, """{"TestMoveSpeed":30}""");
        var old = first["settings"]![0]!["old"]!.ToJsonString();
        await Set(device, $$"""{"TestMoveSpeed":{{old}}}""");

        BitConverter.SingleToInt32Bits(((Percent)Value(device, ControlTestDevice.MoveSpeed)).Value).Should().Be(BitConverter.SingleToInt32Bits(original.Value));
        _saved.Should().HaveCount(2);
    }

    [Fact]
    public async Task UnchangedValue_WritesNothing()
    {
        var device = Disconnected();

        var json = await Set(device, """{"TestMoveSpeed":62.5,"TestMode":"Slow"}""");

        json["changed"]!.GetValue<bool>().Should().BeFalse();
        json["applied"]!.GetValue<string>().Should().Be("none");
        _saved.Should().BeEmpty();
    }

    [Fact]
    public async Task McpOwnedConnection_AppliesLive_AndIsAudited()
    {
        var device = await _h.ConnectedByMcpAsync("CC", withSettings: true);

        var json = await Set(device, """{"TestFactor":2.5}""");

        json["applied"]!.GetValue<string>().Should().Be("live");
        _h.Trace.Entries.ReadSince(0, 500, null).Entries.Should().Contain(e => e.Item.Message.Contains("set_device_settings") && e.Item.Message.Contains("TestFactor 1.5->2.5"));
    }

    [Fact]
    public async Task AppConnectedDevice_IsInUse()
    {
        var device = _h.AddDevice("DD", withSettings: true, repository: _repo.Object);
        await device.ConnectAsync(false, _ => { }, [], true, true, CancellationToken.None);

        (await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":2}"""))).Should().StartWith("device_in_use");
        _saved.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceListedByTheUiProbe_IsInUse()
    {
        var device = Disconnected();
        _h.Probe.InUse = [device.Id];

        (await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":2}"""))).Should().StartWith("device_in_use");
    }

    [Theory]
    [InlineData(DeviceState.Connecting)]
    [InlineData(DeviceState.Disconnecting)]
    public async Task ConnectOrDisconnectInFlight_IsBusy(DeviceState state)
    {
        var device = Disconnected();
        device.Force(state);

        (await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":2}"""))).Should().StartWith("device_busy");
    }

    [Fact]
    public async Task ActiveLease_IsBusy_UntilStopped()
    {
        var device = await _h.ConnectedByMcpAsync("EE", withSettings: true);
        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0.3,"ttlMs":9000}""");

        (await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":2}"""))).Should().StartWith("device_busy");

        await ControlHarness.Run(_h.Set, $$"""{"deviceId":"{{device.Id}}","channel":0,"value":0}""");
        (await Set(device, """{"TestFactor":2}""")).Should().NotBeNull();
    }

    [Fact]
    public async Task RawHold_IsBusy()
    {
        var device = await _h.ConnectedByMcpAsync("FF", withSettings: true);
        _h.Leases.ArmRawHold(device, 5000, _ => { });

        (await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":2}"""))).Should().StartWith("device_busy");
    }

    [Fact]
    public async Task RawLockHeld_IsBusy()
    {
        var device = await _h.ConnectedByMcpAsync("GG", withSettings: true);
        using var held = await _h.Raw.TryLockAsync(device, TimeSpan.FromSeconds(1), CancellationToken.None);

        (await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":2}"""))).Should().StartWith("device_busy");
    }

    [Fact]
    public async Task RepositoryFailure_RestoresTheValuesInMemory()
    {
        var device = Disconnected();
        _repo.Setup(r => r.UpdateDeviceAsync(It.IsAny<DeviceType>(), It.IsAny<string>(), It.IsAny<IEnumerable<NamedSetting>>()))
            .ThrowsAsync(new InvalidOperationException("disk full"));

        var text = await ControlHarness.Fail(_h.SetSettings, Req(device, """{"TestFactor":9,"TestMode":"Fast"}"""));

        text.Should().StartWith("settings_failed").And.Contain("disk full");
        text.Should().Contain("partly saved").And.Contain("read them again").And.NotContain("were not changed");
        Value(device, ControlTestDevice.Factor).Should().Be(1.5);
        Value(device, ControlTestDevice.Mode).Should().Be(TestMode.Slow);
    }

    [Fact]
    public async Task DuplicateSettingNames_AreACleanArgumentError()
    {
        var device = Disconnected();
        var json = Req(device, """{"TestFactor":2,"TestFactor":3}""");

        var ex = await Assert.ThrowsAsync<McpArgumentException>(() => ControlHarness.Run(_h.SetSettings, json));

        ex.Message.Should().Contain("twice");
        Value(device, ControlTestDevice.Factor).Should().Be(1.5);
    }

    [Fact]
    public async Task ConcurrentCalls_AreSerialised()
    {
        var device = Disconnected();
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        var calls = 0;
        _repo.Setup(r => r.UpdateDeviceAsync(It.IsAny<DeviceType>(), It.IsAny<string>(), It.IsAny<IEnumerable<NamedSetting>>()))
            .Returns<DeviceType, string, IEnumerable<NamedSetting>>(async (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await gate.Task;
            });

        var first = Set(device, """{"TestFactor":2}""");
        await entered.Task;
        var second = Set(device, """{"TestFactor":3}""");
        await Task.Delay(100);

        calls.Should().Be(1, "the second call waits for the first to finish");
        gate.SetResult();
        await Task.WhenAll(first, second);
        calls.Should().Be(2);
        Value(device, ControlTestDevice.Factor).Should().Be(3.0);
    }

    [Fact]
    public async Task GetDeviceDecorator_AddsRawKindOptionsAndLimits_AndKeepsTheDisplayValue()
    {
        var device = Disconnected();
        var inner = new GetDeviceTool(_h.DeviceManager.Object, _h.Traffic);
        var tool = new ControlGetDeviceToolDecorator(inner, _h.DeviceManager.Object);

        var json = await ControlHarness.Run(tool, $$"""{"id":"{{device.Id}}"}""");

        var settings = json["settings"]!.AsArray().ToDictionary(s => s!["name"]!.GetValue<string>(), s => s!.AsObject());
        var speed = settings[ControlTestDevice.MoveSpeed];
        speed["value"]!.GetValue<string>().Should().Be("63%");
        speed["raw"]!.GetValue<double>().Should().Be(62.5);
        speed["kind"]!.GetValue<string>().Should().Be("percent");
        speed["min"]!.GetValue<double>().Should().Be(0);
        speed["max"]!.GetValue<double>().Should().Be(100);
        settings[ControlTestDevice.Mode]["options"]!.AsArray().Select(o => o!.GetValue<string>()).Should().Equal("Slow", "Fast");
        settings[ControlTestDevice.Mode]["raw"]!.GetValue<string>().Should().Be("Slow");
        settings[ControlTestDevice.StallProtection]["raw"]!.GetValue<bool>().Should().BeTrue();
        tool.IsReadOnly.Should().BeTrue();
    }

    [Fact]
    public void Schema_AllowsFreeSettingNames()
    {
        var schema = _h.SetSettings.CreateInputSchema();

        schema["properties"]!["settings"]!["additionalProperties"]!["type"]!.AsArray().Should().HaveCount(3);
        schema["required"]!.AsArray().Select(r => r!.GetValue<string>()).Should().Equal("deviceId", "settings");
    }
}
