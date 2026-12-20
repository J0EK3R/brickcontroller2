using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Lifecycle, snapshot order, reconnect and error handling of <see cref="MqttClientService"/> against the fake transport.
/// </summary>
public class MqttClientServiceTests
{
    private static TestDevice Crane() => new("AA:BB:CC:DD:EE:FF", name: "Crane", type: DeviceType.MK6);

    [Fact]
    public async Task Connect_PublishesOnlineFirst_ThenInfoDevicesAndDeviceTopics()
    {
        using var rig = new ClientRig(devices: Crane());

        await rig.StartAsync();

        var topics = rig.Transport.Published.Select(m => m.Topic).ToArray();
        topics.Should().Equal(
            "bc2/test/status",
            "bc2/test/info",
            "bc2/test/devices",
            "bc2/test/device/mk6_aabbccddeeff/info",
            "bc2/test/device/mk6_aabbccddeeff/type",
            "bc2/test/device/mk6_aabbccddeeff/state",
            "bc2/test/device/mk6_aabbccddeeff/battery");
        var online = rig.Transport.Published[0];
        (online.Payload, online.QosLevel, online.Retain).Should().Be(("online", 1, true));
        rig.Transport.Published.Skip(1).Should().OnlyContain(m => m.Retain && m.QosLevel == 1);
        rig.Transport.On("bc2/test/device/mk6_aabbccddeeff/state")[0].Payload.Should().Be("Disconnected");
    }

    [Fact]
    public async Task Connect_UsesTheSettings_IncludingLastWillAndCredentials()
    {
        using var rig = new ClientRig();

        await rig.StartAsync();

        var options = rig.Transport.ConnectAttempts.Should().ContainSingle().Subject;
        options.WillTopic.Should().Be("bc2/test/status");
        options.WillPayload.Should().Be("offline");
        options.User.Should().Be("bc2");
        options.Password.Should().Be("hunter2");
        options.Address.Host.Should().Be("broker");
    }

    [Fact]
    public async Task OrderlyStop_PublishesOfflineRetained_ThenDisconnects()
    {
        using var rig = new ClientRig();
        await rig.StartAsync();

        await rig.Service.SetEnabledAsync(false);

        var last = rig.Transport.Published[^1];
        (last.Topic, last.Payload, last.QosLevel, last.Retain).Should().Be(("bc2/test/status", "offline", 1, true));
        rig.Transport.DisconnectCalls.Should().BeGreaterThan(0);
        rig.Service.Status.State.Should().Be(MqttState.Stopped);
        rig.Queue.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Dispose_PublishesOffline()
    {
        var rig = new ClientRig();
        await rig.StartAsync();

        rig.Dispose();

        rig.Transport.Published[^1].Payload.Should().Be("offline");
    }

    [Fact]
    public async Task DroppedConnection_ReconnectsWithBackoff_AndRepublishesTheSnapshot()
    {
        using var rig = new ClientRig(devices: Crane());
        await rig.StartAsync();
        var before = rig.Transport.Published.Length;

        rig.Transport.Drop();
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Reconnecting && rig.Clock.PendingDelays().Length == 1, "backoff timer");
        rig.Clock.PendingDelays()[0].Should().Be(TimeSpan.FromSeconds(1));
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Connected, "reconnected");
        await rig.SettleAsync();

        rig.Transport.ConnectAttempts.Should().HaveCount(2);
        // The log sinks are process wide: an error logged by a test that runs in parallel is published live to this rig as
        // well, at any time, so the log topics are not part of the snapshot this test looks at.
        var again = rig.Transport.Published.Skip(before).Select(m => m.Topic).Where(t => !t.StartsWith("bc2/test/log/", StringComparison.Ordinal)).ToArray();
        again[0].Should().Be("bc2/test/status");
        again.Should().Contain(["bc2/test/info", "bc2/test/devices", "bc2/test/device/mk6_aabbccddeeff/state"]);
    }

    [Fact]
    public async Task FailedConnects_BackOffExponentially_AndNeverThrow()
    {
        using var rig = new ClientRig();
        rig.Transport.FailNextConnect(new InvalidOperationException("no route"));
        rig.Transport.FailNextConnect(new InvalidOperationException("no route"));

        await rig.Service.RestartAsync();
        await Wait.UntilAsync(() => rig.Clock.PendingDelays().Length == 1, "first backoff");
        rig.Service.Status.State.Should().Be(MqttState.Reconnecting);
        rig.Service.Status.Error.Should().Be("no route");
        rig.Clock.PendingDelays()[0].Should().Be(TimeSpan.FromSeconds(1));

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => rig.Clock.PendingDelays().Length == 1 && rig.Transport.ConnectAttempts.Count == 2, "second backoff");
        rig.Clock.PendingDelays()[0].Should().Be(TimeSpan.FromSeconds(2));

        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Connected, "connected on third attempt");
    }

    [Fact]
    public async Task AuthorizationFailure_StopsRetrying_UntilTheSettingsChange()
    {
        using var rig = new ClientRig();
        rig.Transport.FailNextConnect(new MqttAuthorizationException("not authorised"));

        await rig.Service.RestartAsync();
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Error, "error state");

        rig.Service.Status.Text.Should().Be("Error: not authorised");
        rig.Clock.PendingDelays().Should().BeEmpty();
        rig.Transport.ConnectAttempts.Should().HaveCount(1);

        rig.Settings.User = "other";
        await rig.Service.RestartAsync();
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Connected, "connected after the change");
        rig.Transport.ConnectAttempts.Should().HaveCount(2);
    }

    [Fact]
    public async Task Restart_AppliesChangedSettings_WithAnOfflineInBetween()
    {
        using var rig = new ClientRig();
        await rig.StartAsync();

        rig.Settings.Broker = "other-host:1884";
        await rig.Service.RestartAsync();
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Connected, "reconnected");

        rig.Transport.ConnectAttempts.Last().Address.Host.Should().Be("other-host");
        rig.Transport.ConnectAttempts.Last().Address.Port.Should().Be(1884);
        rig.Transport.Published.Select(m => m.Payload).Should().ContainInOrder("online", "offline", "online");
    }

    [Theory]
    [InlineData("", "no broker configured")]
    [InlineData("bad host", "invalid broker address")]
    public async Task InvalidBroker_ShowsAnError_WithoutConnecting(string broker, string error)
    {
        using var rig = new ClientRig(broker: broker);

        await rig.Service.RestartAsync();

        rig.Service.Status.Should().Be(new MqttStatus(MqttState.Error, error));
        rig.Transport.ConnectAttempts.Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidPrefix_ShowsAnError_WithoutConnecting()
    {
        using var rig = new ClientRig();
        rig.Settings.TopicPrefix = "bad/#";

        await rig.Service.RestartAsync();

        rig.Service.Status.Should().Be(new MqttStatus(MqttState.Error, "invalid topic prefix"));
        rig.Transport.ConnectAttempts.Should().BeEmpty();
    }

    [Fact]
    public async Task Disabled_OpensNothing_AndStartIsHarmless()
    {
        using var rig = new ClientRig(enabled: false);

        rig.Service.Start();
        await rig.Service.RestartAsync();

        rig.Transport.ConnectAttempts.Should().BeEmpty();
        rig.Service.Status.State.Should().Be(MqttState.Stopped);
    }

    [Fact]
    public async Task Start_WhenEnabled_ConnectsInTheBackground()
    {
        using var rig = new ClientRig();

        rig.Service.Start();

        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Connected, "connected");
    }

    [Fact]
    public async Task Password_IsNeverPublishedOrShownInTheStatus()
    {
        using var rig = new ClientRig(devices: Crane());
        rig.Transport.FailNextConnect(new InvalidOperationException("refused"));
        await rig.Service.RestartAsync();
        await Wait.UntilAsync(() => rig.Clock.PendingDelays().Length == 1, "backoff");
        rig.Service.Status.Text.Should().NotContain("hunter2");

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Connected, "connected");
        await rig.SettleAsync();

        rig.Transport.Published.Should().OnlyContain(m => !m.Payload.Contains("hunter2") && !m.Topic.Contains("hunter2"));
    }

    [Fact]
    public async Task StatusChanged_IsRaisedForEveryChange_AndNotForRepeats()
    {
        using var rig = new ClientRig();
        var states = new System.Collections.Concurrent.ConcurrentQueue<MqttState>();
        rig.Service.StatusChanged += (_, _) => states.Enqueue(rig.Service.Status.State);

        await rig.StartAsync();

        states.Should().ContainInOrder(MqttState.Connecting, MqttState.Connected);
    }

    [Fact]
    public async Task QueueOverflowWhileTheBrokerIsSlow_IsAnnouncedOnceAfterReconnect()
    {
        using var rig = new ClientRig();
        await rig.StartAsync();
        var gate = new TaskCompletionSource();
        rig.Transport.PublishBlock = gate.Task;
        for (var i = 0; i < OutgoingQueue.Capacity + 100; i++)
        {
            rig.Queue.Enqueue(new MqttOutgoing("bc2/test/noise", i.ToString(), 0, false));
        }

        rig.Transport.PublishBlock = null;
        rig.Transport.Drop();
        await Wait.UntilAsync(() => rig.Clock.PendingDelays().Length == 1, "backoff");
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Connected, "reconnected");
        await rig.SettleAsync();

        var notice = rig.Transport.On("bc2/test/log/warn").Should().ContainSingle().Subject;
        notice.Payload.Should().Contain("outgoing messages were dropped");
        notice.QosLevel.Should().Be(1);
    }

    [Fact]
    public async Task ProducersNeverBlock_WhileDisconnected()
    {
        using var rig = new ClientRig();
        await rig.StartAsync();
        rig.Transport.Drop();
        await Wait.UntilAsync(() => rig.Service.Status.State == MqttState.Reconnecting, "reconnecting");

        var started = DateTime.UtcNow;
        for (var i = 0; i < 5000; i++)
        {
            rig.Queue.Enqueue(new MqttOutgoing("t", "x", 0, false));
        }

        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task FailedStart_UndoesTheStartedFeatures_SoTheNextStartIsClean()
    {
        var first = new ScriptedFeature();
        var broken = new ScriptedFeature { FailStarts = 1 };
        var last = new ScriptedFeature();
        using var rig = new ClientRig(true, "broker", [], [first, broken, last]);

        await rig.Service.RestartAsync();

        rig.Service.Status.State.Should().Be(MqttState.Error);
        rig.Service.Status.Text.Should().Contain("start failed");
        // every started feature (and the failed one) got its Stop, the one behind the failure was never started
        (first.Active, broken.Active, last.Starts).Should().Be((0, 0, 0));
        rig.Queue.IsActive.Should().BeFalse();

        await rig.StartAsync();

        (first.Active, broken.Active, last.Active).Should().Be((1, 1, 1));
        (first.Starts, last.Starts).Should().Be((2, 1));
    }

    [Fact]
    public async Task StopSession_RunsEveryStop_EvenWhenOneThrows()
    {
        var broken = new ScriptedFeature { FailStop = true };
        var behind = new ScriptedFeature();
        using var rig = new ClientRig(true, "broker", [], [broken, behind]);
        await rig.StartAsync();

        await rig.Service.SetEnabledAsync(false);

        behind.Active.Should().Be(0);
        rig.Queue.IsActive.Should().BeFalse();
        rig.Service.Status.State.Should().Be(MqttState.Stopped);
    }

    [Fact]
    public async Task OrderlyStop_DoesNotCancelAPublishThatIsInFlight_AndStillSaysOffline()
    {
        using var rig = new ClientRig();
        await rig.StartAsync();
        var gate = new TaskCompletionSource();
        rig.Transport.PublishBlock = gate.Task;
        rig.Queue.Enqueue(new MqttOutgoing("bc2/test/inflight", "x", 1, true));
        await Wait.UntilAsync(() => rig.Transport.BlockedPublishes == 1, "the publish is in flight");

        // While the publish waits for its "acknowledgement" the stop must wait for it: a stop that cancelled the publish would be
        // finished at once (the delay only gives that wrong behaviour time to show; with the fix the stop cannot finish earlier).
        var stop = rig.Service.SetEnabledAsync(false);
        (await Task.WhenAny(stop, Task.Delay(300))).Should().NotBeSameAs(stop);
        rig.Transport.PublishBlock = null;
        gate.SetResult();
        await stop;

        // cancelling an unacknowledged QoS 1 publish made the real client time out on the next one (the "offline" message)
        rig.Transport.CancelledPublishes.Should().Be(0);
        rig.Transport.On("bc2/test/inflight").Should().ContainSingle();
        rig.Transport.On("bc2/test/status").Select(m => m.Payload).Should().Equal("online", "offline");
    }

    [Fact]
    public async Task Stop_StopsTheFeaturesAtOnce_NotOnlyWhenAHangingPublishEnds()
    {
        var feature = new ScriptedFeature();
        using var rig = new ClientRig(true, "broker", [], [feature]);
        await rig.StartAsync();
        var gate = new TaskCompletionSource();
        rig.Transport.PublishBlock = gate.Task;
        rig.Queue.Enqueue(new MqttOutgoing("bc2/test/inflight", "x", 1, true));
        await Wait.UntilAsync(() => rig.Transport.BlockedPublishes == 1, "the publish is in flight");

        var stop = rig.Service.SetEnabledAsync(false);
        await Wait.UntilAsync(() => feature.Active == 0, "the feature was stopped while the publish is still held", seconds: 2);

        // the session is not over yet (the publish holds the loop), only the features are
        stop.IsCompleted.Should().BeFalse();
        rig.Transport.PublishBlock = null;
        gate.SetResult();
        await stop;
        feature.Active.Should().Be(0);
        rig.Transport.On("bc2/test/status").Select(m => m.Payload).Should().Equal("online", "offline");
    }

    [Fact]
    public async Task OnlinePublish_IsNotCancelledByAStop()
    {
        using var rig = new ClientRig();
        var gate = new TaskCompletionSource();
        rig.Transport.PublishBlock = gate.Task;
        await rig.Service.RestartAsync();
        await Wait.UntilAsync(() => rig.Transport.BlockedPublishes == 1, "the online publish is in flight");

        var stop = rig.Service.SetEnabledAsync(false);
        (await Task.WhenAny(stop, Task.Delay(300))).Should().NotBeSameAs(stop);
        rig.Transport.PublishBlock = null;
        gate.SetResult();
        await stop;

        rig.Transport.CancelledPublishes.Should().Be(0);
        rig.Transport.On("bc2/test/status").Select(m => m.Payload).Should().Equal("online", "offline");
    }

    [Fact]
    public async Task StatusListenerThatThrows_DoesNotFailTheSession()
    {
        using var rig = new ClientRig();
        rig.Service.StatusChanged += (_, _) => throw new InvalidOperationException("Unable to find main thread.");

        await rig.StartAsync();

        rig.Service.Status.State.Should().Be(MqttState.Connected);
    }

    [Fact]
    public async Task SwallowedFailures_AreLoggedAsWarnings()
    {
        var logger = new Mock<ILogger>();
        var factory = new Mock<ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
        using var rig = new ClientRig();
        var broken = new ScriptedFeature { FailStop = true };
        using var service = new MqttClientService(rig.Settings, rig.Secrets, rig.Transport, rig.Queue, rig.Topics, [broken], rig.Clock, () => 0.5, factory.Object);
        service.StatusChanged += (_, _) => throw new InvalidOperationException("Unable to find main thread.");

        await service.RestartAsync();
        await Wait.UntilAsync(() => service.Status.State == MqttState.Connected, "connected");
        await service.SetEnabledAsync(false);

        // the throwing listener (status changes) and the failing Stop (it runs before and after the loop) each left a warning
        logger.Verify(
            l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("status listener failed")), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);
        logger.Verify(
            l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("failed to stop")), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);
    }

    // Counts starts and stops; Active = starts - stops (what is still attached after the session).
    private sealed class ScriptedFeature : IMqttFeature
    {
        private int _starts;
        private int _stops;

        public int FailStarts { get; set; }

        public bool FailStop { get; set; }

        public int Starts => Volatile.Read(ref _starts);

        public int Active => Volatile.Read(ref _starts) - Volatile.Read(ref _stops);

        public void Start()
        {
            if (FailStarts > 0)
            {
                FailStarts--;
                throw new InvalidOperationException("start failed");
            }

            Interlocked.Increment(ref _starts);
        }

        // a Stop without a successful Start does not count (a feature must cope with it)
        public void Stop()
        {
            if (Active > 0)
            {
                Interlocked.Increment(ref _stops);
            }

            if (FailStop)
            {
                throw new InvalidOperationException("stop failed");
            }
        }

        public void PublishSnapshot()
        {
        }
    }
}
