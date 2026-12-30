// P/creations, P/play and the Home Assistant play node over the real MQTT transport against the in-process broker.
using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public sealed class MqttPlayInfoBrokerTests : IAsyncLifetime
{
    private const string PlayNodeTopic = "homeassistant/device/bc2_abcd1234_play/config";

    private readonly ConcurrentQueue<(string Topic, string Payload, int Qos, bool Retain)> _seen = new();
    private readonly MemoryPreferences _preferences = new();
    private readonly FakePlaySource _source = new();
    private MqttBrokerIntegrationTests.TestBroker _broker = null!;
    private MqttClientService _service = null!;
    private MqttNetTransport _transport = null!;
    private MqttControlSettings _control = null!;

    public async ValueTask InitializeAsync()
    {
        _broker = await MqttBrokerIntegrationTests.TestBroker.StartAsync(0, _seen);
        var devices = new Mock<IDeviceManager>();
        devices.SetupGet(m => m.Devices).Returns([]);
        var creations = new Mock<ICreationManager>();
        creations.SetupGet(m => m.Creations).Returns(new ObservableCollection<Creation> { PlayBuilders.Creation("Crane", PlayBuilders.Profile("Slow")) });

        var settings = new MqttSettings(_preferences, new FakeMqttEnvironment()) { Enabled = true, Broker = $"127.0.0.1:{_broker.Port}", TopicPrefix = "bc2/test" };
        _preferences.Set("DiscoveryInstanceId", "bc2_abcd1234", "Mqtt");
        _control = new MqttControlSettings(_preferences) { AllowControl = true };
        var queue = new OutgoingQueue();
        var topics = new MqttTopics();
        var time = TimeProvider.System;
        var discovery = new DiscoveryPublisher(
            devices.Object, queue, topics, _preferences, new MqttDiscoverySettings(_preferences), new FakeMqttEnvironment(), time,
            new MqttValuesSettings(_preferences), _control, _source);
        var play = new PlayInfoPublisher(queue, topics, _control, _source, creations.Object, time);
        _transport = new MqttNetTransport();
        _service = new MqttClientService(settings, new MemorySecretStore(), _transport, queue, topics, [discovery, play], time, () => 0.5);
        _source.Set(null);
        await _service.RestartAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected && Last("bc2/test/play") is not null, "connected, play published");
    }

    public async ValueTask DisposeAsync()
    {
        _service.Dispose();
        _transport.Dispose();
        await _broker.DisposeAsync();
    }

    // Newest payload the broker saw for a topic (null when none).
    private string? Last(string topic) => _seen.Where(m => m.Topic == topic).Select(m => m.Payload).LastOrDefault();

    [Fact]
    public async Task AfterConnect_CreationsAndPlayAreRetainedQos1()
    {
        await Wait.UntilAsync(() => Last("bc2/test/creations") is not null, "creations");

        _seen.Where(m => m.Topic is "bc2/test/creations" or "bc2/test/play").Should().OnlyContain(m => m.Retain && m.Qos == 1);
        Last("bc2/test/creations").Should().Contain("\"Crane\"");
        Last("bc2/test/play").Should().Be("{\"payloadVersion\":1,\"active\":false}");
    }

    [Fact]
    public async Task APlayStart_PublishesPlay_AndThePlayNode_AndTheEndClearsTheNode()
    {
        _source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], ["a"]));

        await Wait.UntilAsync(() => Last("bc2/test/play")?.Contains("\"active\":true") == true, "play topic");
        await Wait.UntilAsync(() => Last(PlayNodeTopic)?.Contains("axis_x") == true, "play node");
        var cmps = JsonDocument.Parse(Last(PlayNodeTopic)!).RootElement.GetProperty("cmps");
        cmps.EnumerateObject().Select(p => p.Name).Should().Equal("axis_x", "tap_a", "hold_a");

        _source.Set(null);

        await Wait.UntilAsync(() => Last("bc2/test/play")?.Contains("\"active\":false") == true, "play ended");
        await Wait.UntilAsync(() => Last(PlayNodeTopic) == string.Empty, "play node cleared");
    }

    [Fact]
    public async Task ControlOff_ClearsBothTopics_AndHasNoPlayNode()
    {
        _control.AllowControl = false;
        await _service.RestartAsync();

        await Wait.UntilAsync(() => Last("bc2/test/creations") == string.Empty && Last("bc2/test/play") == string.Empty, "cleared");
        _source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        await Task.Delay(700);

        Last(PlayNodeTopic).Should().BeNull("control is off: no play node");
        Last("bc2/test/play").Should().Be(string.Empty);
    }
}
