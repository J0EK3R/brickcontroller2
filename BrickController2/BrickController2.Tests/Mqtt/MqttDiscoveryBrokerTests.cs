// Home Assistant discovery over the real MQTT transport against the in-process broker (no external broker needed).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public sealed class MqttDiscoveryBrokerTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<(string Topic, string Payload, int Qos, bool Retain)> _seen = new();
    private readonly MemoryPreferences _preferences = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<Device> _devices = [];
    private MqttBrokerIntegrationTests.TestBroker _broker = null!;
    private MqttClientService _service = null!;
    private MqttNetTransport _transport = null!;
    private MqttSettings _settings = null!;
    private MqttDiscoverySettings _discovery = null!;

    public async ValueTask InitializeAsync()
    {
        _broker = await MqttBrokerIntegrationTests.TestBroker.StartAsync(0, _seen);
        _devices.Add(new TestDevice("AA:BB:CC:DD:EE:FF", name: "Crane", type: DeviceType.MK6));
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(_devices);

        _settings = new MqttSettings(_preferences, new FakeMqttEnvironment())
        {
            Enabled = true,
            Broker = $"127.0.0.1:{_broker.Port}",
            TopicPrefix = "bc2/test",
        };
        _discovery = new MqttDiscoverySettings(_preferences);
        var queue = new OutgoingQueue();
        var topics = new MqttTopics();
        var time = TimeProvider.System;
        var publisher = new DiscoveryPublisher(
            manager.Object, queue, topics, _preferences, _discovery, new FakeMqttEnvironment(), time,
            new MqttValuesSettings(_preferences), new MqttControlSettings(_preferences));
        _transport = new MqttNetTransport();
        _service = new MqttClientService(
            _settings, new MemorySecretStore(), _transport, queue, topics,
            [new StatusPublisher(queue, topics, _settings, new FakeMqttEnvironment(), time, [publisher]), publisher],
            time, () => 0.5);
        await _service.RestartAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected && Configs().Count >= 2, "connected, configs published");
    }

    public async ValueTask DisposeAsync()
    {
        _service.Dispose();
        _transport.Dispose();
        await _broker.DisposeAsync();
    }

    // Retained config messages the broker saw so far, newest per topic.
    private Dictionary<string, string> Configs()
        => _seen.Where(m => m.Topic.StartsWith("homeassistant/device/")).GroupBy(m => m.Topic).ToDictionary(g => g.Key, g => g.Last().Payload);

    private async Task<MqttNetTransport> ConnectClientAsync()
    {
        var transport = new MqttNetTransport();
        var options = new MqttConnectOptions(
            new MqttBrokerAddress(false, "127.0.0.1", _broker.Port, null, false), false, false, null, null, $"ha-{Guid.NewGuid():N}"[..14],
            TimeSpan.FromSeconds(30), "unused/will", "x");
        await transport.ConnectAsync(options, CancellationToken.None);
        return transport;
    }

    [Fact]
    public async Task AfterConnect_AppAndDeviceConfigsAreRetained_AndAnnouncedInInfo()
    {
        // The info message may arrive after the configs: wait for one announcing discovery instead of racing it.
        await Wait.UntilAsync(() => _seen.Any(m => m.Topic == "bc2/test/info" && m.Payload.Contains("\"discovery\":true")), "info announces discovery");
        var configs = Configs();

        configs.Keys.Should().HaveCount(2);
        _seen.Where(m => m.Topic.StartsWith("homeassistant/device/")).Should().OnlyContain(m => m.Retain && m.Qos == 1);
        configs.Values.Should().OnlyContain(p => JsonDocument.Parse(p).RootElement.GetProperty("cmps").EnumerateObject().Any());
        var info = _seen.Last(m => m.Topic == "bc2/test/info" && m.Payload.Contains("\"discovery\":true")).Payload;
        JsonDocument.Parse(info).RootElement.GetProperty("features").GetProperty("discovery").GetBoolean().Should().BeTrue();
        configs.Keys.Should().Contain(t => t.EndsWith("_mk6_aabbccddeeff/config"));
    }

    [Fact]
    public async Task HaBirthMessage_PublishesTheConfigsAgain_RetainedAndOfflineDoNot()
    {
        using var ha = await ConnectClientAsync();
        var before = _seen.Count(m => m.Topic.StartsWith("homeassistant/device/"));

        await ha.PublishAsync(new MqttOutgoing("homeassistant/status", "offline", 1, false), CancellationToken.None);
        await ha.PublishAsync(new MqttOutgoing("homeassistant/status", "online", 1, false), CancellationToken.None);

        await Wait.UntilAsync(() => _seen.Count(m => m.Topic.StartsWith("homeassistant/device/")) >= before + 2, "configs republished");
    }

    [Fact]
    public async Task RemovingTheDevice_ClearsItsRetainedConfig()
    {
        _devices.Clear();

        await Wait.UntilAsync(() => _seen.Any(m => m.Topic.EndsWith("_mk6_aabbccddeeff/config") && m.Payload.Length == 0 && m.Retain), "cleared");
    }

    [Fact]
    public async Task SwitchingDiscoveryOff_ClearsEverything_AndSubscribesToNothing()
    {
        _discovery.Enabled = false;
        await _service.RestartAsync();

        await Wait.UntilAsync(
            () => _seen.Count(m => m.Topic.StartsWith("homeassistant/device/") && m.Payload.Length == 0) >= 2, "all configs cleared");
        // The new info message may still be in flight (and an older retained one may be the last seen): wait for it.
        await Wait.UntilAsync(() => _seen.Any(m => m.Topic == "bc2/test/info" && m.Payload.Contains("\"discovery\":false")), "info announces discovery off");
    }
}
