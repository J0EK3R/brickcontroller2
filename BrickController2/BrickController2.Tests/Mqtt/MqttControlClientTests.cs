// Tests of the client service as host of the control source: subscriptions after every (re)connect, message hand-over,
// connection loss notification, refusal, and the control source behind a fake transport.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

// the control tests make devices apply outputs, which the static output observers see (for example the live value publisher of
// other tests): they run in the observer collection, one class after the other
[Collection("DeviceOutputObservers")]
public class MqttControlClientTests : IDisposable
{
    private readonly RecordingDevice _motor = new("00:00:00:00:00:01");
    private readonly ControlRig _control;
    private readonly FakeTransport _transport = new();
    private readonly SnapshotProbe _probe = new();
    private readonly OutgoingQueue _queue = new();
    private readonly MqttClientService _service;

    public MqttControlClientTests() : this(allowControl: true)
    {
    }

    private MqttControlClientTests(bool allowControl)
    {
        _control = new ControlRig(allowControl, _motor);
        _control.Settings.Enabled = true;
        _control.Settings.Broker = "broker";
        _control.Settings.TopicPrefix = ControlRig.Prefix;
        var secrets = new MemorySecretStore { Secret = "hunter2" };
        _service = new MqttClientService(_control.Settings, secrets, _transport, _queue, _control.Topics,
            [_probe, _control.Feature], _control.Clock, () => 0.5);
    }

    // Counts how often a snapshot was requested.
    private sealed class SnapshotProbe : IMqttFeature
    {
        public int Snapshots;

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void PublishSnapshot() => Snapshots++;
    }

    // A subscriber that always throws: it must not break the receive loop or the other subscribers.
    private sealed class ThrowingSubscriber : IMqttFeature, IMqttSubscriber
    {
        public IReadOnlyList<MqttSubscription> Subscriptions => [];

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void PublishSnapshot()
        {
        }

        public void OnMessage(MqttReceived message, IMqttSessionActions session) => throw new InvalidOperationException("boom");

        public void OnSubscribeResult(MqttSubscription subscription, bool granted) => throw new InvalidOperationException("boom");

        public void OnConnectionLost() => throw new InvalidOperationException("boom");
    }

    // A feature whose Start fails as often as scripted.
    private sealed class FailingStartFeature : IMqttFeature
    {
        public int FailStarts = 1;

        public void Start()
        {
            if (FailStarts-- > 0)
            {
                throw new InvalidOperationException("start failed");
            }
        }

        public void Stop()
        {
        }

        public void PublishSnapshot()
        {
        }
    }

    [Fact]
    public async Task SessionStart_WithoutAMainThread_StillConnects_AndTheManagerAddsTheDeviceLater()
    {
        _control.Dispatcher.Mode = DispatchMode.NoMainThread;

        await _service.RestartAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected, "connected");

        _service.Status.State.Should().Be(MqttState.Connected);
        _control.Gate.IsActive.Should().BeTrue();
        _control.Manager.GetInputDevices().Should().BeEmpty();
        _transport.Subscriptions.Select(s => s.Filter).Should().Contain($"{ControlRig.Prefix}/input/1/#");

        // the window exists now and the first listener appears: the manager calls Initialize, the gate is set
        _control.Dispatcher.Mode = DispatchMode.Inline;
        _control.Listen();

        _control.Manager.GetInputDevices().Should().ContainSingle();
    }

    [Fact]
    public async Task FailedStart_LeavesControlOff_AndTheRestartSubscribesEverythingOnce()
    {
        var failing = new FailingStartFeature();
        using var service = new MqttClientService(_control.Settings, new MemorySecretStore { Secret = "hunter2" }, _transport, new OutgoingQueue(),
            _control.Topics, [_control.Feature, failing], _control.Clock, () => 0.5);

        await service.RestartAsync();

        service.Status.State.Should().Be(MqttState.Error);
        _control.Gate.IsActive.Should().BeFalse();
        _control.Feature.Subscriptions.Should().BeEmpty();

        await service.RestartAsync();
        await Wait.UntilAsync(() => service.Status.State == MqttState.Connected, "connected");

        _control.Gate.IsActive.Should().BeTrue();
        _transport.Subscriptions.Select(s => s.Filter).Should().Equal($"{ControlRig.Prefix}/input/1/#", $"{ControlRig.Prefix}/cmd/+");
    }

    // A feature whose Start blocks until the test releases it (a slow start of the features).
    private sealed class BlockingStartFeature : IMqttFeature
    {
        public ManualResetEventSlim Release { get; } = new();

        public ManualResetEventSlim Entered { get; } = new();

        public void Start()
        {
            Entered.Set();
            Release.Wait();
        }

        public void Stop()
        {
        }

        public void PublishSnapshot()
        {
        }
    }

    // Holds a publish in flight (the loop waits for it) with a held input and a running motor; returns the gate that releases it.
    private async Task<TaskCompletionSource> HoldPublishWithHeldInputAsync()
    {
        await StartAsync();
        Publish("input/1/axis/x", "1");
        await Wait.UntilAsync(() => _control.ValuesOf("x").Length == 1, "held");
        var gate = new TaskCompletionSource();
        _transport.PublishBlock = gate.Task;
        _queue.Enqueue(new MqttOutgoing("bc2/test/inflight", "x", 1, false));
        await Wait.UntilAsync(() => _transport.BlockedPublishes == 1, "the publish is in flight");
        return gate;
    }

    private async Task ReleaseAsync(TaskCompletionSource gate, Task stop)
    {
        _transport.PublishBlock = null;
        gate.SetResult();
        await stop;
    }

    [Fact]
    public async Task SwitchingMqttOff_StopsControlAndTheDevicesAtOnce_EvenWhileAPublishHoldsTheLoop()
    {
        var gate = await HoldPublishWithHeldInputAsync();

        var stop = _service.SetEnabledAsync(false);
        await Wait.UntilAsync(() => !_control.Gate.IsActive && _motor.Last(0) == 0f, "control off and the motor stopped before the publish ends", seconds: 2);

        stop.IsCompleted.Should().BeFalse();
        Publish("input/1/axis/y", "1");
        Publish("cmd/refresh", "1");
        _control.ValuesOf("y").Should().BeEmpty("a message that arrives after the switch-off has no effect");
        _control.ValuesOf("x").Should().Equal(1f, 0f);
        await ReleaseAsync(gate, stop);
        _control.Gate.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task SwitchingAllowControlOff_StopsControlAtOnce_EvenWhileAPublishHoldsTheLoop()
    {
        var gate = await HoldPublishWithHeldInputAsync();

        _control.ControlSettings.AllowControl = false;
        var restart = _service.RestartAsync();
        await Wait.UntilAsync(() => !_control.Gate.IsActive && _motor.Last(0) == 0f, "control off and the motor stopped before the publish ends", seconds: 2);

        restart.IsCompleted.Should().BeFalse();
        Publish("input/1/axis/y", "1");
        _control.ValuesOf("y").Should().BeEmpty();
        await ReleaseAsync(gate, restart);
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected, "reconnected without control");
        _control.Gate.IsActive.Should().BeFalse();
        _control.Feature.Subscriptions.Should().BeEmpty();
    }

    [Fact]
    public async Task AStopWhileTheFeaturesStart_LeavesControlOff()
    {
        var slow = new BlockingStartFeature();
        using var service = new MqttClientService(_control.Settings, new MemorySecretStore { Secret = "hunter2" }, _transport, new OutgoingQueue(),
            _control.Topics, [_control.Feature, slow], _control.Clock, () => 0.5);

        var start = Task.Run(service.RestartAsync);
        await Wait.UntilAsync(() => slow.Entered.IsSet, "the features are starting");
        _control.Gate.IsActive.Should().BeTrue("the control feature was already started");
        var stop = service.SetEnabledAsync(false);
        stop.IsCompleted.Should().BeFalse("the stop waits for the start (both run under the service gate)");
        slow.Release.Set();
        await start;
        await stop;

        _control.Gate.IsActive.Should().BeFalse();
        _control.Feature.Subscriptions.Should().BeEmpty();
        _control.Manager.GetInputDevices().Should().BeEmpty();
    }

    private async Task StartAsync()
    {
        await _service.RestartAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected, "connected");
        _control.Listen();
    }

    private async Task ReconnectAsync()
    {
        _transport.Drop();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Reconnecting && _control.Clock.PendingDelays().Contains(TimeSpan.FromSeconds(1)), "backoff timer");
        _control.Clock.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected && _transport.ConnectAttempts.Count >= 2, "reconnected");
    }

    private void Publish(string suffix, string payload, bool retain = false)
        => _transport.Receive(new MqttReceived($"{ControlRig.Prefix}/{suffix}", payload, retain));

    public void Dispose()
    {
        _service.Dispose();
        _control.Dispose();
    }

    [Fact]
    public async Task Connect_SubscribesBothFilters_AfterTheOnlineMessage()
    {
        await StartAsync();

        _transport.Subscriptions.Should().Equal(("bc2/test/input/1/#", 0), ("bc2/test/cmd/+", 1));
        _transport.Published[0].Topic.Should().Be("bc2/test/status");
    }

    [Fact]
    public async Task EveryReconnect_SubscribesAgain()
    {
        await StartAsync();

        await ReconnectAsync();
        _transport.Subscriptions.Should().HaveCount(4);

        await ReconnectAsync();
        _transport.Subscriptions.Should().HaveCount(6);
        _transport.Subscriptions.Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task AfterAReconnect_MessagesArriveAgain()
    {
        await StartAsync();
        await ReconnectAsync();
        _control.Events.Clear();

        Publish("input/1/axis/x", "0.5");

        _control.ValuesOf("x").Should().Equal(0.5f);
    }

    [Fact]
    public async Task WhenControlIsOff_NothingIsSubscribed()
    {
        _control.ControlSettings.AllowControl = false;

        await StartAsync();

        _transport.Subscriptions.Should().BeEmpty();
        Publish("input/1/axis/x", "1");
        Publish("cmd/stop_all", "1");
        _control.Events.Should().BeEmpty();
        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task SwitchingControlOff_RestartsTheSession_WithoutSubscriptions_AndStopsEverything()
    {
        await StartAsync();
        Publish("input/1/axis/x", "1");

        _control.ControlSettings.AllowControl = false;
        await _service.RestartAsync();
        await Wait.UntilAsync(() => _service.Status.State == MqttState.Connected, "connected again");

        _transport.Subscriptions.Should().HaveCount(2, "no new subscription in the second session");
        _motor.Last(0).Should().Be(0f);
        _control.Manager.GetInputDevices().Should().BeEmpty();
        _control.Events.Clear();
        Publish("input/1/axis/x", "1");
        _control.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task SwitchingMqttOff_StopsEverything_AndDetachesTheHandler()
    {
        await StartAsync();
        Publish("input/1/axis/x", "1");

        await _service.SetEnabledAsync(false);

        _motor.Last(0).Should().Be(0f);
        _control.Events.Clear();
        Publish("input/1/axis/x", "1");
        _control.Events.Should().BeEmpty("the handler is detached when the session ends");
    }

    [Fact]
    public async Task ADroppedConnection_StopsEverything_AtOnce()
    {
        await StartAsync();
        Publish("input/1/axis/x", "1");

        _transport.Drop();

        _motor.Last(0).Should().Be(0f);
        _control.ValuesOf("x").Should().Equal(1f, 0f);
        _control.Clock.PendingDelays().Should().NotBeEmpty();
    }

    [Fact]
    public async Task ADroppedConnection_AfterwardsKeepsHeldKeysBlocked()
    {
        await StartAsync();
        Publish("input/1/axis/x", "1");
        await ReconnectAsync();
        _control.Events.Clear();

        Publish("input/1/axis/x", "1");
        Publish("input/1/axis/x", "0");
        Publish("input/1/axis/x", "0.5");

        _control.ValuesOf("x").Should().Equal(0.5f);
    }

    [Fact]
    public async Task ADroppedConnection_DoesNotTouchTheDevices_WhenMqttNeverMovedAnything()
    {
        await StartAsync();

        await ReconnectAsync();

        _motor.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task RetainedMessages_AreIgnored_WhenTheBrokerReplaysThemAtSubscribeTime()
    {
        await StartAsync();

        Publish("input/1/axis/x", "1", retain: true);

        _control.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task RefusedSubscription_DoesNotEndTheSession()
    {
        _transport.RefuseSubscriptions = true;

        await StartAsync();

        _service.Status.State.Should().Be(MqttState.Connected);
        _transport.ConnectAttempts.Should().HaveCount(1, "no reconnect loop");
        _control.Logs.Lines.Should().Contain(l => l.Message.Contains("refused"));
    }

    [Fact]
    public async Task RefreshCommand_RepublishesTheSnapshotOfAllFeatures()
    {
        await StartAsync();
        var before = _probe.Snapshots;

        Publish("cmd/refresh", "1");

        _probe.Snapshots.Should().Be(before + 1);
    }

    [Fact]
    public async Task AFailingSubscriber_DoesNotBreakTheOthers()
    {
        var failing = new MqttClientService(_control.Settings, new MemorySecretStore { Secret = "x" }, _transport, new OutgoingQueue(), _control.Topics,
            [new ThrowingSubscriber(), _control.Feature], _control.Clock, () => 0.5);
        using var _ = failing;
        await failing.RestartAsync();
        await Wait.UntilAsync(() => failing.Status.State == MqttState.Connected, "connected");
        _control.Listen();

        Publish("input/1/axis/x", "0.5");
        _transport.Drop();

        _control.ValuesOf("x").Should().Equal(0.5f, 0f);
    }
}
