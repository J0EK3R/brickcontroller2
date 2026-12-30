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
    private System.Collections.ObjectModel.ObservableCollection<Device> _devices = null!;

    public async ValueTask InitializeAsync()
    {
        _broker = await MqttBrokerIntegrationTests.TestBroker.StartAsync(0, _seen);
        _device = new TestDevice("AA:BB:CC:DD:EE:FF", name: "Crane", type: DeviceType.MK6);
        _device.SetState(DeviceState.Connected);
        _devices = new System.Collections.ObjectModel.ObservableCollection<Device> { _device };
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(_devices);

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
    public async Task Values_ReachTheSubscriber_WithQosZero_Retained()
    {
        var (watcher, received) = await SubscribeAsync("bc2/test/device/+/channel/+");
        using var _ = watcher;
        await WaitForInitialZerosAsync(received);
        received.Clear();

        _device.ApplyOutput(0, 0.5f);
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "0.5"), "first value");
        _device.ApplyOutput(0, 0f);
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "0"), "zero");

        // messages that reach a live subscriber are delivered without the retain flag (MQTT 3.1.1), so check what the broker stored
        received.Select(m => (m.Topic, m.Payload)).Should().Equal(
            ("bc2/test/device/mk6_aabbccddeeff/channel/0", "0.5"),
            ("bc2/test/device/mk6_aabbccddeeff/channel/0", "0"));
        _seen.Where(m => m.Topic.Contains("/channel/")).Should().OnlyContain(m => m.Qos == 0 && m.Retain);
    }

    [Fact]
    public async Task ALateSubscriber_GetsTheCurrentValueOfEveryChannel_AsRetainedMessage()
    {
        _device.ApplyOutput(0, 0.5f);
        await Wait.UntilAsync(() => _seen.Any(m => m.Payload == "0.5"), "value published");

        var (watcher, received) = await SubscribeAsync("bc2/test/device/+/channel/+");
        using var _ = watcher;
        // Retained messages are queued for the new subscription before anything published later: the marker the watcher gets
        // back comes after every retained message that exists (no fixed delay).
        await watcher.PublishAsync(new MqttOutgoing("bc2/test/device/marker/channel/0", "m", 0, false), CancellationToken.None);
        await Wait.UntilAsync(() => received.Any(m => m.Topic == "bc2/test/device/marker/channel/0"), "marker delivered");

        var retained = received.Where(m => m.Topic != "bc2/test/device/marker/channel/0").ToList();
        retained.Should().OnlyContain(m => m.Retain);
        retained.Single(m => m.Topic.EndsWith("/channel/0")).Payload.Should().Be("0.5");
        retained.Single(m => m.Topic.EndsWith("/channel/1")).Payload.Should().Be("0");
    }

    [Fact]
    public async Task ADeviceThatConnectsLater_PublishesZeroForEveryChannel()
    {
        var late = new TestDevice("11:22:33:44:55:66", name: "Late", type: DeviceType.MK6);
        _devices.Add(late);
        var (watcher, received) = await SubscribeAsync("bc2/test/device/mk6_112233445566/channel/+");
        using var _ = watcher;

        late.SetState(DeviceState.Connected);

        await Wait.UntilAsync(() => received.Count(m => m.Payload == "0") >= 2, "initial zeros");
        received.Select(m => m.Topic).Distinct().Should().BeEquivalentTo(
            ["bc2/test/device/mk6_112233445566/channel/0", "bc2/test/device/mk6_112233445566/channel/1"]);
    }

    [Fact]
    public async Task ARemovedDevice_LeavesNoRetainedChannelTopic()
    {
        _device.ApplyOutput(0, 0.5f);
        await Wait.UntilAsync(() => _seen.Any(m => m.Payload == "0.5"), "value published");

        _devices.Remove(_device);
        // The publisher clears the channels one after the other (QoS 1): the retained state is only clean once EVERY channel
        // has been cleared. Waiting for channel 0 alone let a late subscriber still get the retained value of channel 1.
        for (var channel = 0; channel < _device.NumberOfChannels; channel++)
        {
            var suffix = $"/channel/{channel}";
            await Wait.UntilAsync(() => _seen.Any(m => m.Topic.EndsWith(suffix) && m.Payload.Length == 0), $"channel {channel} cleared");
        }

        var (watcher, received) = await SubscribeAsync("bc2/test/device/+/channel/+");
        using var _ = watcher;
        await watcher.PublishAsync(new MqttOutgoing("bc2/test/device/marker/channel/0", "m", 0, false), CancellationToken.None);
        await Wait.UntilAsync(() => received.Any(m => m.Topic == "bc2/test/device/marker/channel/0"), "marker delivered");

        received.Where(m => m.Topic != "bc2/test/device/marker/channel/0").Should().BeEmpty();
        // nothing may re-create a retained topic after its clear (a throttled value that left the throttler late would)
        foreach (var group in _seen.Where(m => m.Topic.Contains("/channel/") && !m.Topic.Contains("/marker/")).GroupBy(m => m.Topic))
        {
            group.Last().Payload.Should().BeEmpty($"{group.Key} must end with the clear");
        }
    }

    // The snapshot after the connect publishes a retained 0 for both channels of the connected device.
    private static Task WaitForInitialZerosAsync(ConcurrentQueue<MqttReceived> received)
        => Wait.UntilAsync(() => received.Count >= 2, "initial zeros");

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
