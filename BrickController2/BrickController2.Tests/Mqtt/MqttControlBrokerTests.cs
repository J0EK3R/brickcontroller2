// The control source and the real MqttNetTransport against an in-process MQTTnet broker on the loopback interface
// (no external broker needed): subscriptions, delivery, the RETAIN rules, re-subscribe after a broker restart, refusal.
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Xunit;

namespace BrickController2.Tests.Mqtt;

// the control tests make devices apply outputs, which the static output observers see (for example the live value publisher of
// other tests): they run in the observer collection, one class after the other
[Collection("DeviceOutputObservers")]
public sealed class MqttControlBrokerTests : IAsyncLifetime
{
    private readonly RecordingDevice _motor = new("00:00:00:00:00:01");
    private ControlRig _control = null!;
    private MqttServer _server = null!;
    private int _port;
    private Func<string, bool> _refuse = _ => false;
    private MqttNetTransport _transport = null!;
    private MqttClientService _service = null!;
    private MqttNetTransport _publisher = null!;

    public async ValueTask InitializeAsync()
    {
        _port = FreePort();
        await StartBrokerAsync();
        _control = new ControlRig(true, _motor);
        _control.Settings.Enabled = true;
        _control.Settings.Broker = $"127.0.0.1:{_port}";
        _control.Settings.Tls = MqttTlsMode.Off;
        _control.Settings.User = string.Empty;
        _control.Settings.TopicPrefix = ControlRig.Prefix;
        _transport = new MqttNetTransport();
        _service = new MqttClientService(_control.Settings, new MemorySecretStore(), _transport, new OutgoingQueue(), _control.Topics,
            [_control.Feature], TimeProvider.System, () => 0.5);
        _publisher = new MqttNetTransport();
    }

    public async ValueTask DisposeAsync()
    {
        _service.Dispose();
        _transport.Dispose();
        _publisher.Dispose();
        _control.Dispose();
        if (_server.IsStarted)
        {
            await _server.StopAsync();
        }

        _server.Dispose();
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task StartBrokerAsync()
    {
        var options = new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(_port).Build();
        _server = new MqttServerFactory().CreateMqttServer(options);
        // an access control list: the filter can be refused
        _server.InterceptingSubscriptionAsync += args =>
        {
            if (_refuse(args.TopicFilter.Topic))
            {
                args.ProcessSubscription = false;
                args.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
            }

            return Task.CompletedTask;
        };
        await _server.StartAsync();
    }

    private async Task StartAppAsync()
    {
        await _service.RestartAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected, "connected");
        _control.Listen();
    }

    private async Task ConnectPublisherAsync()
    {
        var options = new MqttConnectOptions(new MqttBrokerAddress(false, "127.0.0.1", _port, null, false), false, false, null, null,
            $"pub-{Guid.NewGuid():N}"[..16], TimeSpan.FromSeconds(30), "unused/will", "x");
        await _publisher.ConnectAsync(options, CancellationToken.None);
    }

    private async Task PublishAsync(string suffix, string payload, bool retain = false, int qos = 1)
        => await _publisher.PublishAsync(new MqttOutgoing($"{ControlRig.Prefix}/{suffix}", payload, qos, retain), CancellationToken.None);

    [Fact]
    public async Task AMessageFromAnotherClient_MovesTheController()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();

        await PublishAsync("input/1/axis/x", "0.5");

        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "event");
        _control.ValuesOf("x").Should().Equal(0.5f);
    }

    [Fact]
    public async Task ARetainedMessage_PublishedBeforeTheAppSubscribed_IsIgnored()
    {
        await ConnectPublisherAsync();
        await PublishAsync("input/1/axis/x", "1", retain: true);
        await PublishAsync("cmd/stop_all", "1", retain: true);

        await StartAppAsync();
        await Wait.UntilAsync(() => _control.Feature.DroppedCount(MqttControlRejection.Retained) == 2, "replay seen and dropped");

        _control.Events.Should().BeEmpty();
        _motor.Writes.Should().BeEmpty("a retained stop_all is a replay, not a command");

        await PublishAsync("input/1/axis/x", "0.25");
        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "a live message still works");
    }

    [Fact]
    public async Task ARetainedMessage_PublishedWhileTheAppIsSubscribed_IsDeliveredOnceAsAnOrdinaryMessage()
    {
        // MQTT 3.1.1: a live message to an existing subscription carries RETAIN=0, so a publisher that uses -r moves a motor
        // once (and the watchdog stops it); the retained copy stays on the broker and is ignored at the next subscribe.
        await StartAppAsync();
        await ConnectPublisherAsync();

        await PublishAsync("input/1/axis/x", "0.5", retain: true);

        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "delivered live");
        _control.Feature.DroppedCount(MqttControlRejection.Retained).Should().Be(0);
    }

    [Fact]
    public async Task AnOversizedPayload_IsDroppedBeforeItIsDecoded()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();

        await PublishAsync("input/1/axis/x", new string('1', MqttNetTransport.MaxInboundPayloadBytes + 1));
        await PublishAsync("input/1/axis/y", "0.5");

        await Wait.UntilAsync(() => _control.ValuesOf("y").Length == 1, "the next message arrived");
        _control.ValuesOf("x").Should().BeEmpty();
        _control.Feature.DroppedCount(MqttControlRejection.InvalidValue).Should().Be(0, "the message never reached the parser");
    }

    [Fact]
    public async Task AnOversizedStopAll_StillStops_WithoutItsPayloadBeingRead()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();
        await PublishAsync("input/1/axis/x", "1");
        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "held");

        await PublishAsync("cmd/stop_all", new string('z', MqttNetTransport.MaxInboundPayloadBytes * 4));

        await Wait.UntilAsync(() => _motor.Last(0) == 0f && _control.ValuesOf("x").Length == 2, "stopped by the oversized command");
        _control.ValuesOf("x").Should().Equal(1f, 0f);
    }

    [Fact]
    public async Task AnAbruptBrokerStop_StopsEverything_ThenTheAppResubscribes_AndNewMessagesWork()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();
        await PublishAsync("input/1/axis/x", "1");
        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "held");

        await _server.StopAsync();

        await Wait.UntilAsync(() => _motor.Last(0) == 0f && _control.ValuesOf("x").Length == 2, "stopped because the connection was lost");
        _control.ValuesOf("x").Should().Equal(1f, 0f);

        _server.Dispose();
        await StartBrokerAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected, "reconnected", seconds: 15);
        _publisher.Dispose();
        _publisher = new MqttNetTransport();
        await ConnectPublisherAsync();

        // the held key is blocked until it is neutral, then the new subscription delivers again
        await PublishAsync("input/1/axis/x", "1");
        await PublishAsync("input/1/axis/x", "0");
        await PublishAsync("input/1/axis/x", "0.5");
        await Wait.UntilAsync(() => _control.ValuesOf("x").SequenceEqual([1f, 0f, 0.5f]), "events after the reconnect", seconds: 10);
    }

    [Fact]
    public async Task ARefusedSubscription_KeepsTheSessionAlive_AndIsLogged()
    {
        _refuse = filter => filter.Contains("/input/");

        await StartAppAsync();
        await ConnectPublisherAsync();
        await PublishAsync("input/1/axis/x", "0.5");
        await Wait.UntilAsync(() => _control.Logs.Lines.Any(l => l.Message.Contains("refused")), "the refusal was logged");

        _service.Status.State.Should().Be(MqttState.Connected);
        _control.Events.Should().BeEmpty();
        _control.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("refused"));
    }

    [Fact]
    public async Task TheStopCommand_ArrivesWithQos1_AndStops()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();

        await PublishAsync("cmd/stop_all", "1");

        await Wait.UntilAsync(() => _motor.Last(0) == 0f, "stopped");
    }

    [Fact]
    public async Task WhenControlIsOff_TheBrokerSeesNoSubscriptionAtAll()
    {
        _control.ControlSettings.AllowControl = false;
        var subscribed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _server.ClientSubscribedTopicAsync += args =>
        {
            subscribed.Enqueue(args.TopicFilter.Topic);
            return Task.CompletedTask;
        };

        await StartAppAsync();
        await ConnectPublisherAsync();
        await PublishAsync("input/1/axis/x", "1");
        await PublishAsync("cmd/stop_all", "1");
        await Task.Delay(200);

        subscribed.Should().BeEmpty();
        _control.Events.Should().BeEmpty();
        _motor.Writes.Should().BeEmpty();
    }
}
