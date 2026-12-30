using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// The real <see cref="MqttNetTransport"/> against an in-process MQTTnet broker on the loopback interface
/// (no external broker needed). A tiny TCP proxy sits between client and broker so a connection can be cut abruptly.
/// </summary>
public sealed class MqttBrokerIntegrationTests : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _cleanup = [];
    private readonly ConcurrentQueue<(string Topic, string Payload, int Qos, bool Retain)> _seen = new();
    private TestBroker _broker = null!;
    private TcpProxy _proxy = null!;

    public async ValueTask InitializeAsync()
    {
        _broker = await TestBroker.StartAsync(0, _seen);
        _proxy = TcpProxy.Start(_broker.Port);
        _cleanup.Add(_proxy);
        _cleanup.Add(_broker);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(_cleanup))
        {
            await item.DisposeAsync();
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------

    // The client under test: real transport, real clock, devices and log features like the module wires them.
    private sealed class LiveClient : IDisposable
    {
        public LiveClient(int port, ObservableCollectionHost devices, string? user = null, string? password = null, MemoryPreferences? published = null)
        {
            Settings = new MqttSettings(new MemoryPreferences(), new FakeMqttEnvironment())
            {
                Enabled = true,
                Broker = $"127.0.0.1:{port}",
                TopicPrefix = "bc2/it",
                User = user ?? string.Empty,
            };
            Settings.LogLevel = MqttLogLevelSetting.Warning;
            Secrets.Secret = password;
            var time = TimeProvider.System;
            Log = new MqttLogPipeline(Queue, Topics, Settings, time);
            Transport = new MqttNetTransport();
            Service = new MqttClientService(
                Settings, Secrets, Transport, Queue, Topics,
                [new StatusPublisher(Queue, Topics, Settings, new FakeMqttEnvironment(), time, []), new DevicePublisher(devices.Manager, Queue, Topics, published ?? new MemoryPreferences()), Log],
                time, () => 0.5);
        }

        public MqttSettings Settings { get; }
        public MemorySecretStore Secrets { get; } = new();
        public OutgoingQueue Queue { get; } = new();
        public MqttTopics Topics { get; } = new();
        public MqttLogPipeline Log { get; }
        public MqttNetTransport Transport { get; }
        public MqttClientService Service { get; }

        public void Dispose()
        {
            Service.Dispose();
            Transport.Dispose();
        }
    }

    // Wraps a device manager mock with a real observable list.
    private sealed class ObservableCollectionHost
    {
        public ObservableCollectionHost(params Device[] devices)
        {
            List = new System.Collections.ObjectModel.ObservableCollection<Device>(devices);
            var mock = new Mock<IDeviceManager>();
            mock.SetupGet(m => m.Devices).Returns(List);
            Manager = mock.Object;
        }

        public System.Collections.ObjectModel.ObservableCollection<Device> List { get; }
        public IDeviceManager Manager { get; }
    }

    // A second client (our own transport) that subscribes and records what it receives.
    private static async Task<(MqttNetTransport Transport, ConcurrentQueue<MqttReceived> Received)> SubscribeAsync(int port, string filter)
    {
        var transport = new MqttNetTransport();
        var received = new ConcurrentQueue<MqttReceived>();
        transport.MessageReceived += (_, message) => received.Enqueue(message);
        var options = new MqttConnectOptions(
            new MqttBrokerAddress(false, "127.0.0.1", port, null, false), false, false, null, null, $"watcher-{Guid.NewGuid():N}"[..16],
            TimeSpan.FromSeconds(30), "unused/will", "x");
        await transport.ConnectAsync(options, CancellationToken.None);
        await transport.SubscribeAsync(filter, 1, CancellationToken.None);
        return (transport, received);
    }

    private static TestDevice Crane() => new("AA:BB:CC:DD:EE:FF", name: "Crane", type: DeviceType.MK6);

    // ---- tests ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RetainedStatus_IsSeenByALateSubscriber_WithTheSnapshot()
    {
        using var client = new LiveClient(_broker.Port, new ObservableCollectionHost(Crane()));
        await client.Service.RestartAsync();
        string[] expected = ["bc2/it/status", "bc2/it/info", "bc2/it/devices", "bc2/it/device/mk6_aabbccddeeff/state"];
        // the whole snapshot is on the broker before the late subscriber appears, so every message it gets is a retained replay
        await Wait.UntilAsync(() => client.Service.Status.State == MqttState.Connected && expected.All(t => _seen.Any(m => m.Topic == t)) && _seen.Any(m => m.Topic.EndsWith("/battery")), "snapshot published");

        var (watcher, received) = await SubscribeAsync(_broker.Port, "bc2/it/#");
        using var _ = watcher;
        await Wait.UntilAsync(() => expected.All(t => received.Any(m => m.Topic == t)), "retained messages delivered");

        received.Single(m => m.Topic == "bc2/it/status").Should().Be(new MqttReceived("bc2/it/status", "online", true));
        // The log topics are live, not retained: the log sinks are process wide, so an error logged by a test that runs in
        // parallel reaches this client's log feed at any time. Everything else the late subscriber gets is a retained replay.
        received.Where(m => !m.Topic.StartsWith("bc2/it/log/", StringComparison.Ordinal)).Should().OnlyContain(m => m.Retain);
    }

    [Fact]
    public async Task RetainedTopicsOfADeviceRemovedWhileOffline_AreGoneForALateSubscriber()
    {
        var published = new MemoryPreferences(); // survives the "app restart" between the two clients
        using (var first = new LiveClient(_broker.Port, new ObservableCollectionHost(Crane()), published: published))
        {
            await first.Service.RestartAsync();
            await Wait.UntilAsync(() => _seen.Any(m => m.Topic.EndsWith("/battery")), "device topics published");
        }

        // the device was removed while the app was closed; the second start sees an empty device list
        using var second = new LiveClient(_broker.Port, new ObservableCollectionHost(), published: published);
        await second.Service.RestartAsync();
        await Wait.UntilAsync(() => second.Service.Status.State == MqttState.Connected, "connected");
        // all three topics of the device are cleared one after the other (state, battery, info, type): wait for the last one too
        await Wait.UntilAsync(() => new[] { "/state", "/battery", "/info", "/type" }.All(suffix => _seen.Any(m => m.Topic.EndsWith(suffix) && m.Payload.Length == 0)), "clearing messages arrived");

        var (watcher, received) = await SubscribeAsync(_broker.Port, "bc2/it/device/#");
        using var _ = watcher;
        // Retained messages are queued for the new subscription before anything published later: a marker that the watcher
        // receives back therefore comes after every retained message that exists (no fixed delay).
        await watcher.PublishAsync(new MqttOutgoing("bc2/it/device/marker", "m", 1, false), CancellationToken.None);
        await Wait.UntilAsync(() => received.Any(m => m.Topic == "bc2/it/device/marker"), "marker delivered");
        received.Where(m => m.Topic != "bc2/it/device/marker").Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceStateChange_ReachesTheSubscriber_WithQosOneAndRetain()
    {
        var device = Crane();
        using var client = new LiveClient(_broker.Port, new ObservableCollectionHost(device));
        var (watcher, received) = await SubscribeAsync(_broker.Port, "bc2/it/device/+/state");
        using var _ = watcher;
        await client.Service.RestartAsync();
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "Disconnected"), "initial state");

        device.SetState(DeviceState.Connected);

        await Wait.UntilAsync(() => received.Any(m => m.Payload == "Connected"), "state change");
        _seen.Should().Contain(m => m.Topic == "bc2/it/device/mk6_aabbccddeeff/state" && m.Payload == "Connected" && m.Qos == 1 && m.Retain);
    }

    [Fact]
    public async Task WarningLogLine_ReachesTheWarnTopic_AsJson_WithoutRetain()
    {
        using var client = new LiveClient(_broker.Port, new ObservableCollectionHost());
        var (watcher, received) = await SubscribeAsync(_broker.Port, "bc2/it/log/#");
        using var _ = watcher;
        await client.Service.RestartAsync();
        await Wait.UntilAsync(() => client.Service.Status.State == MqttState.Connected, "connected");

        new MqttLoggerProvider(client.Log).CreateLogger("Some.Category").LogWarning("device {Name} lost", "Crane");

        await Wait.UntilAsync(() => received.Any(m => m.Topic == "bc2/it/log/warn"), "log line");
        var line = received.Single(m => m.Topic == "bc2/it/log/warn");
        line.Payload.Should().Contain("device Crane lost").And.Contain("\"source\":\"Some.Category\"");
        line.Retain.Should().BeFalse();
        _seen.Should().Contain(m => m.Topic == "bc2/it/log/warn" && m.Qos == 1 && !m.Retain);
    }

    [Fact]
    public async Task AbruptConnectionLoss_DeliversTheLastWill_AndTheClientReconnects()
    {
        using var client = new LiveClient(_proxy.Port, new ObservableCollectionHost());
        var (watcher, received) = await SubscribeAsync(_broker.Port, "bc2/it/status");
        using var _ = watcher;
        await client.Service.RestartAsync();
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "online"), "online");

        _proxy.CutAll();

        // first the client has to notice the cut, otherwise the state below could still be the old "Connected"
        await Wait.UntilAsync(() => client.Service.Status.State != MqttState.Connected, "client sees the cut", seconds: 20);
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "offline"), "last will", seconds: 20);
        _seen.Should().Contain(m => m.Topic == "bc2/it/status" && m.Payload == "offline" && m.Qos == 1 && m.Retain);
        await Wait.UntilAsync(
            () => received.Count(m => m.Payload == "online") >= 2 && client.Service.Status.State == MqttState.Connected,
            "reconnect publishes online again and the client is connected",
            seconds: 30);
    }

    [Fact]
    public async Task OrderlyStop_PublishesOfflineRetained()
    {
        using var client = new LiveClient(_broker.Port, new ObservableCollectionHost());
        var (watcher, received) = await SubscribeAsync(_broker.Port, "bc2/it/status");
        using var _ = watcher;
        await client.Service.RestartAsync();
        await Wait.UntilAsync(() => received.Any(m => m.Payload == "online"), "online");

        await client.Service.SetEnabledAsync(false);

        await Wait.UntilAsync(() => received.Any(m => m.Payload == "offline"), "offline");
        client.Service.Status.State.Should().Be(MqttState.Stopped);
    }

    [Fact]
    public async Task Credentials_AreAcceptedOrRejectedByTheBroker()
    {
        _broker.RequireLogin("bc2", "hunter2");

        using var good = new LiveClient(_broker.Port, new ObservableCollectionHost(), "bc2", "hunter2");
        await good.Service.RestartAsync();
        await Wait.UntilAsync(() => good.Service.Status.State == MqttState.Connected, "accepted");
        await good.Service.SetEnabledAsync(false);

        using var bad = new LiveClient(_broker.Port, new ObservableCollectionHost(), "bc2", "wrong");
        await bad.Service.RestartAsync();
        await Wait.UntilAsync(() => bad.Service.Status.State == MqttState.Error, "rejected");

        bad.Service.Status.Error.Should().Be("not authorised");
        bad.Service.Status.Text.Should().NotContain("wrong");
    }

    [Fact]
    public async Task BrokerRestart_TheClientReconnects_AndRepublishesTheSnapshot()
    {
        using var client = new LiveClient(_broker.Port, new ObservableCollectionHost(Crane()));
        await client.Service.RestartAsync();
        await Wait.UntilAsync(() => client.Service.Status.State == MqttState.Connected, "connected");
        var port = _broker.Port;

        await _broker.DisposeAsync();
        await Wait.UntilAsync(() => client.Service.Status.State == MqttState.Reconnecting, "noticed the loss", seconds: 15);
        _broker = await TestBroker.StartAsync(port, _seen);
        _cleanup.Add(_broker);

        var (watcher, received) = await SubscribeAsync(port, "bc2/it/#");
        using var _ = watcher;
        await Wait.UntilAsync(() => received.Any(m => m.Topic == "bc2/it/device/mk6_aabbccddeeff/state") && received.Any(m => m.Topic == "bc2/it/status"), "snapshot after the restart", seconds: 30);
        received.Single(m => m.Topic == "bc2/it/status").Payload.Should().Be("online");
        client.Service.Status.State.Should().Be(MqttState.Connected);
    }

    // ---- infrastructure -----------------------------------------------------------------------------------------------

    // The in-process broker: records every published message and can demand a login.
    internal sealed class TestBroker : IAsyncDisposable
    {
        private readonly MqttServer _server;
        private string? _user;
        private string? _password;

        private TestBroker(MqttServer server, int port)
        {
            _server = server;
            Port = port;
        }

        public int Port { get; }

        public static async Task<TestBroker> StartAsync(int port, ConcurrentQueue<(string, string, int, bool)> seen)
        {
            if (port == 0)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
            }

            var options = new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build();
            var server = new MqttServerFactory().CreateMqttServer(options);
            var broker = new TestBroker(server, port);
            server.ValidatingConnectionAsync += args =>
            {
                if (broker._user is not null && (args.UserName != broker._user || args.Password != broker._password))
                {
                    args.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                }

                return Task.CompletedTask;
            };
            server.InterceptingPublishAsync += args =>
            {
                var message = args.ApplicationMessage;
                seen.Enqueue((message.Topic, Encoding.UTF8.GetString(message.Payload.ToArray()), (int)message.QualityOfServiceLevel, message.Retain));
                return Task.CompletedTask;
            };
            await server.StartAsync();
            return broker;
        }

        public void RequireLogin(string user, string password)
        {
            _user = user;
            _password = password;
        }

        public async ValueTask DisposeAsync()
        {
            if (_server.IsStarted)
            {
                await _server.StopAsync();
            }

            _server.Dispose();
        }
    }

    // Forwards every connection to the broker and can close them all without any MQTT goodbye.
    private sealed class TcpProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly ConcurrentBag<TcpClient> _sockets = [];
        private readonly CancellationTokenSource _stop = new();

        private TcpProxy(TcpListener listener, int brokerPort)
        {
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptLoopAsync(brokerPort));
        }

        public int Port { get; }

        public static TcpProxy Start(int brokerPort)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new TcpProxy(listener, brokerPort);
        }

        public void CutAll()
        {
            foreach (var socket in _sockets)
            {
                try
                {
                    socket.Client.LingerState = new LingerOption(true, 0); // reset instead of a graceful close
                    socket.Close();
                }
                catch (Exception)
                {
                    // already closed
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            CutAll();
            return ValueTask.CompletedTask;
        }

        private async Task AcceptLoopAsync(int brokerPort)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var upstream = new TcpClient();
                    await upstream.ConnectAsync(IPAddress.Loopback, brokerPort, _stop.Token);
                    _sockets.Add(client);
                    _sockets.Add(upstream);
                    _ = Pump(client, upstream);
                    _ = Pump(upstream, client);
                }
            }
            catch (Exception)
            {
                // proxy shut down
            }
        }

        private static async Task Pump(TcpClient from, TcpClient to)
        {
            try
            {
                await from.GetStream().CopyToAsync(to.GetStream());
            }
            catch (Exception)
            {
                // one side was closed
            }
            finally
            {
                to.Close();
            }
        }
    }
}
