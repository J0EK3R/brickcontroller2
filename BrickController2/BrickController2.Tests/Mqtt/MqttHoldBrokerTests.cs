// Hold messages through an in-process MQTTnet broker on the loopback interface (no external broker needed): the real
// transport and the real control source; the watchdog clock is fake so the hold time passes at once.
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
public sealed class MqttHoldBrokerTests : IAsyncLifetime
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
    public async Task AHoldFromAnotherClient_MovesTheAxis_AndEndsAtItsDeadline_WithoutAnyRepetition()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();

        await PublishAsync("input/1/axis/x/hold", "{\"value\":0.5,\"seconds\":6}");
        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "the hold value");

        _control.Advance(TimeSpan.FromSeconds(5));
        _control.ValuesOf("x").Should().Equal(0.5f); // longer than the 2 s lease rule, still held
        _control.Advance(TimeSpan.FromMilliseconds(1250));

        _control.ValuesOf("x").Should().Equal(0.5f, 0f);
    }

    [Fact]
    public async Task AButtonTap_IsPressedAndReleased()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();

        await PublishAsync("input/1/button/a/hold", "{\"seconds\":0.2}");
        await Wait.UntilAsync(() => _control.ValuesOf("a").Length == 1, "the press");
        _control.Advance(TimeSpan.FromMilliseconds(250));

        _control.ValuesOf("a").Should().Equal(1f, 0f);
    }

    [Fact]
    public async Task ARetainedHold_PublishedBeforeTheAppSubscribed_IsIgnored()
    {
        await ConnectPublisherAsync();
        await PublishAsync("input/1/axis/x/hold", "{\"value\":1,\"seconds\":5}", retain: true);

        await StartAppAsync();
        await Wait.UntilAsync(() => _control.Feature.DroppedCount(MqttControlRejection.Retained) == 1, "replay seen and dropped");

        _control.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task StopAllFromTheBroker_EndsAHold_AndTheKeyWaitsForNeutral()
    {
        await StartAppAsync();
        await ConnectPublisherAsync();
        await PublishAsync("input/1/axis/x/hold", "{\"value\":0.5,\"seconds\":6}");
        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "the hold value");

        await PublishAsync("cmd/stop_all", "1");
        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 2, "the stop");
        await PublishAsync("input/1/axis/x/hold", "{\"value\":0.5,\"seconds\":6}");
        await Wait.UntilAsync(() => _control.Feature.DroppedCount(MqttControlRejection.Blocked) == 1, "blocked");

        _control.ValuesOf("x").Should().Equal(0.5f, 0f);
    }
}
