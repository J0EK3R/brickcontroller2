// Tests of the review fixes of task 105: late Disconnected events, bounded Dispose time, feature flags in the info payload.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public class MqttReviewFixTests
{
    /// <summary>
    /// Transport that connects, keeps the Disconnected handler even after it was removed (an event that was already
    /// in flight) and can make publishing hang forever once connected.
    /// </summary>
    private sealed class ScriptedTransport : IMqttTransport
    {
        private EventHandler? _captured;
        private int _connected;

        /// <inheritdoc />
        public event EventHandler? Disconnected
        {
            add => _captured += value;
            remove
            {
                // deliberately keeps the handler: models an event raised by the library after the unsubscribe
            }
        }

        /// <inheritdoc />
        public event EventHandler<MqttReceived>? MessageReceived
        {
            add { }
            remove { }
        }

        /// <summary>
        /// When true, PublishAsync and DisconnectAsync never complete (they ignore the token).
        /// </summary>
        public bool HangAfterConnect { get; set; }

        /// <inheritdoc />
        public bool IsConnected => Volatile.Read(ref _connected) == 1;

        /// <summary>
        /// Raises the captured Disconnected handler.
        /// </summary>
        public void RaiseLateDisconnected() => _captured?.Invoke(this, EventArgs.Empty);

        /// <inheritdoc />
        public Task ConnectAsync(MqttConnectOptions options, CancellationToken token)
        {
            Volatile.Write(ref _connected, 1);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task DisconnectAsync(CancellationToken token)
            => HangAfterConnect ? new TaskCompletionSource().Task : Task.CompletedTask;

        /// <inheritdoc />
        public Task PublishAsync(MqttOutgoing message, CancellationToken token)
            => HangAfterConnect && message.Payload == "offline" ? new TaskCompletionSource().Task : Task.CompletedTask;

        /// <inheritdoc />
        public Task<bool> SubscribeAsync(string filter, int qos, CancellationToken token) => Task.FromResult(true);
    }

    private static MqttClientService CreateService(ScriptedTransport transport)
    {
        var settings = new MqttSettings(new MemoryPreferences(), new FakeMqttEnvironment())
        {
            Enabled = true,
            Broker = "broker",
            TopicPrefix = "bc2/test",
        };
        return new MqttClientService(settings, new MemorySecretStore(), transport, new OutgoingQueue(), new MqttTopics(), [], TimeProvider.System, () => 0.5);
    }

    [Fact]
    public async Task DisconnectedEventAfterTheConnectionEnded_DoesNotThrow()
    {
        var transport = new ScriptedTransport();
        using var service = CreateService(transport);
        await service.RestartAsync();
        await Wait.UntilAsync(() => service.Status.State == MqttState.Connected, "connected");
        await service.SetEnabledAsync(false); // ends the connection; its linked token source is disposed

        var late = () => transport.RaiseLateDisconnected();

        late.Should().NotThrow();
    }

    [Fact]
    public async Task Dispose_ReturnsWithinTheBudget_EvenWhenTheTransportHangs()
    {
        var transport = new ScriptedTransport();
        var service = CreateService(transport);
        await service.RestartAsync();
        await Wait.UntilAsync(() => service.Status.State == MqttState.Connected, "connected");
        transport.HangAfterConnect = true;

        var watch = Stopwatch.StartNew();
        service.Dispose();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// A flag with a fixed state.
    /// </summary>
    private sealed class Flag(string name, bool enabled) : IMqttFeatureFlag
    {
        public string Name => name;

        public bool IsEnabled => enabled;
    }

    [Fact]
    public void Flags_SwitchValuesAndControl_OthersStayFalse()
    {
        var rig = new ClientRig();
        var publisher = new StatusPublisher(rig.Queue, rig.Topics, rig.Settings, new FakeMqttEnvironment(), rig.Clock, [new Flag("values", true)]);
        rig.Topics.SetPrefix("bc2/test");
        rig.Queue.SetActive(true);
        publisher.Start();

        publisher.PublishSnapshot();

        rig.Queue.Reader.TryRead(out var info).Should().BeTrue();
        var features = JsonDocument.Parse(info.Payload).RootElement.GetProperty("features");
        features.GetProperty("values").GetBoolean().Should().BeTrue();
        features.GetProperty("control").GetBoolean().Should().BeFalse();
        features.GetProperty("log").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void AppInfo_WithoutFlags_IsIdenticalToTheDefault()
    {
        var time = new DateTimeOffset(2026, 12, 13, 13, 5, 9, TimeSpan.Zero);

        MqttPayloads.AppInfo("1", "p", "c", time, true, new Dictionary<string, bool>())
            .Should().Be(MqttPayloads.AppInfo("1", "p", "c", time, true));
    }
}
