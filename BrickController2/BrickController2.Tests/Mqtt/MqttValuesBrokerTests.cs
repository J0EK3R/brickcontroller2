// Channel values over the real MQTT transport against the in-process broker (no external broker needed).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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

[Collection("DeviceOutputObservers")]
public sealed class MqttValuesBrokerTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<(string Topic, string Payload, int Qos, bool Retain)> _seen = new();
    private MqttBrokerIntegrationTests.TestBroker _broker = null!;
    private MqttClientService _service = null!;
    private OutputValuePublisher _publisher = null!;
    private MqttNetTransport _transport = null!;
    private TestDevice _device = null!;

    public async ValueTask InitializeAsync()
    {
        _broker = await MqttBrokerIntegrationTests.TestBroker.StartAsync(0, _seen);
        _device = new TestDevice("AA:BB:CC:DD:EE:FF", name: "Crane", type: DeviceType.MK6);
        _device.SetState(DeviceState.Connected);
        var devices = new System.Collections.ObjectModel.ObservableCollection<Device> { _device };
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(devices);

        var preferences = new MemoryPreferences();
        var settings = new MqttSettings(preferences, new FakeMqttEnvironment())
        {
            Enabled = true,
            Broker = $"127.0.0.1:{_broker.Port}",
            TopicPrefix = "bc2/test",
        };
        var queue = new OutgoingQueue();
        var topics = new MqttTopics();
        var time = TimeProvider.System;
        _publisher = new OutputValuePublisher(manager.Object, queue, topics, new MqttValuesSettings(preferences), time);
        _transport = new MqttNetTransport();
        _service = new MqttClientService(
            settings, new MemorySecretStore(), _transport, queue, topics,
            [new StatusPublisher(queue, topics, settings, new FakeMqttEnvironment(), time, [_publisher]), _publisher],
            time, () => 0.5);
        await _service.RestartAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected && _seen.Any(m => m.Topic == "bc2/test/info"), "connected");
    }

    public async ValueTask DisposeAsync()
    {
        _service.Dispose();
        _transport.Dispose();
        await _broker.DisposeAsync();
    }

    // A subscriber (our own transport) that records what it receives.
    private async Task<(MqttNetTransport Transport, ConcurrentQueue<MqttReceived> Received)> SubscribeAsync(string filter)
    {
        var transport = new MqttNetTransport();
        var received = new ConcurrentQueue<MqttReceived>();
        transport.MessageReceived += (_, message) => received.Enqueue(message);
        var options = new MqttConnectOptions(
            new MqttBrokerAddress(false, "127.0.0.1", _broker.Port, null, false), false, false, null, null, $"watcher-{Guid.NewGuid():N}"[..16],
            TimeSpan.FromSeconds(30), "unused/will", "x");
        await transport.ConnectAsync(options, CancellationToken.None);
        await transport.SubscribeAsync(filter, 0, CancellationToken.None);
        return (transport, received);
    }

    [Fact]
    public async Task Values_ReachTheSubscriber_WithQosZero_NotRetained()
    {
        var (watcher, received) = await SubscribeAsync("bc2/test/device/+/channel/+");
        using var _ = watcher;

        _device.ApplyOutput(0, 0.5f);
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "0.5"), "first value");
        _device.ApplyOutput(0, 0f);
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "0"), "zero");

        received.Select(m => (m.Topic, m.Payload, m.Retain)).Should().Equal(
            ("bc2/test/device/mk6_aabbccddeeff/channel/0", "0.5", false),
            ("bc2/test/device/mk6_aabbccddeeff/channel/0", "0", false));
        _seen.Where(m => m.Topic.Contains("/channel/")).Should().OnlyContain(m => m.Qos == 0 && !m.Retain);
    }

    [Fact]
    public async Task ALateSubscriber_SeesNoRetainedChannelMessage()
    {
        _device.ApplyOutput(0, 0.5f);
        await Wait.UntilAsync(() => _seen.Any(m => m.Topic.Contains("/channel/")), "value published");

        var (watcher, received) = await SubscribeAsync("bc2/test/device/+/channel/+");
        using var _ = watcher;
        // Retained messages are queued for the new subscription before anything published later: the marker the watcher gets
        // back comes after every retained message that exists (no fixed delay).
        await watcher.PublishAsync(new MqttOutgoing("bc2/test/device/marker/channel/0", "m", 0, false), CancellationToken.None);
        await Wait.UntilAsync(() => received.Any(m => m.Topic == "bc2/test/device/marker/channel/0"), "marker delivered");

        received.Where(m => m.Topic != "bc2/test/device/marker/channel/0").Should().BeEmpty();
    }

    [Fact]
    public async Task ABurst_IsThrottled_AndTheLastValueArrives()
    {
        var (watcher, received) = await SubscribeAsync("bc2/test/device/+/channel/+");
        using var _ = watcher;

        for (var i = 1; i <= 50; i++)
        {
            _device.ApplyOutput(0, i / 100f);
            await Task.Delay(1);
        }

        await Wait.UntilAsync(() => received.Any(m => m.Payload == "0.5"), "last value");
        received.Count.Should().BeLessThan(25, "at most one message per 100 ms and channel");
    }
}
