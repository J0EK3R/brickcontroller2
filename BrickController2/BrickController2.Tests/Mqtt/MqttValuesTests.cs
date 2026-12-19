// Tests of the channel value publishing: throttler (fake clock), publisher (fake queue / fake transport), setting and row.
// The observer registry of the core is static: these tests run in the same xunit collection as the registry tests.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
public class MqttValuesTests
{
    private const string ChannelTopic = "bc2/test/device/mk6_aabbccddeeff/channel/";
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    // ---- throttler -----------------------------------------------------------------------------------------------------

    private static (OutputThrottler Throttler, FakeClock Clock, List<(string Group, int Channel, float Value)> Sent) NewThrottler()
    {
        var clock = new FakeClock();
        var sent = new List<(string, int, float)>();
        return (new OutputThrottler(clock, Interval, (g, c, v) => sent.Add((g, c, v))), clock, sent);
    }

    [Fact]
    public void Throttler_SendsTheFirstValueAtOnce_AlsoZero()
    {
        var (throttler, _, sent) = NewThrottler();

        throttler.Offer("d", 0, 0f);
        throttler.Offer("d", 1, 0.5f);

        sent.Should().Equal(("d", 0, 0f), ("d", 1, 0.5f));
    }

    [Fact]
    public void Throttler_HoldsValuesInsideTheInterval_AndSendsTheNewestAtTheEnd()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("d", 0, 0.1f);

        clock.Advance(TimeSpan.FromMilliseconds(30));
        throttler.Offer("d", 0, 0.2f);
        throttler.Offer("d", 0, 0.3f);
        throttler.Offer("d", 0, 0.4f);
        sent.Should().HaveCount(1);
        clock.PendingDelays().Should().ContainSingle().Which.Should().Be(TimeSpan.FromMilliseconds(70));

        clock.Advance(TimeSpan.FromMilliseconds(70));

        sent.Select(s => s.Value).Should().Equal(0.1f, 0.4f);
    }

    [Fact]
    public void Throttler_SendsAtOnce_WhenTheIntervalIsOver()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("d", 0, 0.1f);
        clock.Advance(Interval);

        throttler.Offer("d", 0, 0.2f);

        sent.Select(s => s.Value).Should().Equal(0.1f, 0.2f);
        clock.PendingDelays().Should().BeEmpty();
    }

    [Fact]
    public void Throttler_DropsEqualValues_AndValuesEqualAfterRounding()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("d", 0, 0.5f);
        clock.Advance(Interval);

        throttler.Offer("d", 0, 0.5f);
        throttler.Offer("d", 0, 0.50004f);

        sent.Should().HaveCount(1);
        clock.PendingDelays().Should().BeEmpty();
    }

    [Fact]
    public void Throttler_ZeroIsSentAtOnce_AndCancelsTheHeldValue()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("d", 0, 0.5f);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        throttler.Offer("d", 0, 0.7f);

        throttler.Offer("d", 0, 0f);
        clock.Advance(Interval);

        sent.Select(s => s.Value).Should().Equal(0.5f, 0f);
    }

    [Fact]
    public void Throttler_SignChangeIsSentAtOnce()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("d", 0, 0.5f);
        clock.Advance(TimeSpan.FromMilliseconds(10));

        throttler.Offer("d", 0, -0.5f);

        sent.Select(s => s.Value).Should().Equal(0.5f, -0.5f);
    }

    [Fact]
    public void Throttler_ReturningToTheLastSentValue_DropsTheHeldOne()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("d", 0, 0.5f);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        throttler.Offer("d", 0, 0.6f);

        throttler.Offer("d", 0, 0.5f);
        clock.Advance(Interval);

        sent.Should().HaveCount(1);
    }

    [Fact]
    public void Throttler_NegativeZeroAndTinyValuesBecomeZero()
    {
        OutputThrottler.Round(-0.0004f).Should().Be(0f);
        float.IsNegative(OutputThrottler.Round(-0.0004f)).Should().BeFalse();
        var (throttler, _, sent) = NewThrottler();

        throttler.Offer("d", 0, -0.0004f);

        sent.Should().Equal(("d", 0, 0f));
        MqttPayloads.Number(sent[0].Value).Should().Be("0");
    }

    [Fact]
    public void Throttler_ChannelsAndGroupsAreIndependent()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("a", 0, 0.1f);
        clock.Advance(TimeSpan.FromMilliseconds(10));

        throttler.Offer("a", 1, 0.2f);
        throttler.Offer("b", 0, 0.3f);

        sent.Should().HaveCount(3);
    }

    [Fact]
    public void Throttler_FlushZeros_SendsZeroOnlyForNonZeroChannelsOfTheGroup()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("a", 0, 0.5f);
        throttler.Offer("a", 1, 0f);
        throttler.Offer("b", 0, 0.5f);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        throttler.Offer("a", 0, 0.6f); // held
        sent.Clear();

        throttler.FlushZeros("a");
        clock.Advance(Interval);

        sent.Should().Equal(("a", 0, 0f));
    }

    [Fact]
    public void Throttler_Dispose_CancelsTheTimer()
    {
        var (throttler, clock, sent) = NewThrottler();
        throttler.Offer("d", 0, 0.1f);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        throttler.Offer("d", 0, 0.2f);

        throttler.Dispose();
        clock.Advance(Interval);

        sent.Should().HaveCount(1);
        clock.PendingDelays().Should().BeEmpty();
    }

    // ---- publisher ------------------------------------------------------------------------------------------------------

    private static TestDevice Crane() => new("AA:BB:CC:DD:EE:FF", name: "Crane", type: DeviceType.MK6);

    private sealed class Fixture : IDisposable
    {
        public Fixture(bool publishValues = true, params Device[] devices)
        {
            Rig = new ClientRig(true, "broker", devices);
            Rig.Topics.SetPrefix("bc2/test");
            Rig.Queue.SetActive(true);
            Rig.Queue.SetConnected(true);
            Settings = new MqttValuesSettings(new MemoryPreferences()) { PublishValues = publishValues };
            Publisher = new OutputValuePublisher(Rig.DeviceManager, Rig.Queue, Rig.Topics, Settings, Rig.Clock);
        }

        public ClientRig Rig { get; }
        public MqttValuesSettings Settings { get; }
        public OutputValuePublisher Publisher { get; }

        public MqttOutgoing[] Take()
        {
            var items = new List<MqttOutgoing>();
            while (Rig.Queue.Reader.TryRead(out var message))
            {
                items.Add(message);
            }

            return [.. items];
        }

        public void Dispose()
        {
            Publisher.Stop();
            Rig.Dispose();
        }
    }

    private static TestDevice ConnectedCrane()
    {
        var device = Crane();
        device.SetState(DeviceState.Connected);
        return device;
    }

    [Fact]
    public void Publisher_RegistersTheObserverOnlyWhenTheSettingIsOn()
    {
        using var on = new Fixture(true);
        using var off = new Fixture(false);

        off.Publisher.Start();
        DeviceOutputObservers.HasObservers.Should().BeFalse();
        off.Publisher.IsEnabled.Should().BeFalse();

        on.Publisher.Start();
        DeviceOutputObservers.HasObservers.Should().BeTrue();
        on.Publisher.IsEnabled.Should().BeTrue();
        on.Publisher.Name.Should().Be("values");
    }

    [Fact]
    public void Publisher_ValueChange_QueuesOneQosZeroMessage_Retained()
    {
        var device = ConnectedCrane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();

        device.ApplyOutput(0, 0.5f);
        device.ApplyOutput(0, 0.5f);

        var message = f.Take().Should().ContainSingle().Subject;
        (message.Topic, message.Payload, message.QosLevel, message.Retain).Should().Be((ChannelTopic + "0", "0.5", 0, true));
    }

    [Fact]
    public void Publisher_QueuesNothing_WhileNotConnectedToTheBroker()
    {
        var device = ConnectedCrane();
        using var f = new Fixture(true, device);
        f.Rig.Queue.SetConnected(false);
        f.Publisher.Start();

        device.ApplyOutput(0, 0.5f);

        f.Take().Should().BeEmpty();
    }

    [Fact]
    public void Publisher_IgnoresDevicesThatAreNotConnected()
    {
        var device = Crane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();

        device.ApplyOutput(0, 0.5f);

        f.Take().Should().BeEmpty();
    }

    [Fact]
    public void Publisher_DeviceLeavesConnected_PublishesZero_AndTheSameValueIsReportedAgainLater()
    {
        var device = ConnectedCrane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();
        device.ApplyOutput(0, 0.5f);
        device.ApplyOutput(1, 0f);
        f.Take();

        device.SetState(DeviceState.Disconnected);

        var zero = f.Take().Should().ContainSingle().Subject;
        (zero.Topic, zero.Payload).Should().Be((ChannelTopic + "0", "0"));

        device.SetState(DeviceState.Connected);
        f.Rig.Clock.Advance(Interval); // the zero started a new interval
        device.ApplyOutput(0, 0.5f);
        f.Take().Should().ContainSingle().Which.Payload.Should().Be("0.5");
    }

    [Fact]
    public void Publisher_Snapshot_ReplaysTheLastValuesOfConnectedDevices()
    {
        var device = ConnectedCrane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();
        device.ApplyOutput(0, 0.5f);
        device.ApplyOutput(1, 0f);
        f.Take();

        f.Publisher.PublishSnapshot();

        f.Take().Select(m => (m.Topic, m.Payload, m.QosLevel, m.Retain)).Should().BeEquivalentTo(
            [(ChannelTopic + "0", "0.5", 0, true), (ChannelTopic + "1", "0", 0, true)]);
    }

    [Fact]
    public void Publisher_Snapshot_AddsAZeroForChannelsWithoutAValue()
    {
        var device = ConnectedCrane(); // two channels
        using var f = new Fixture(true, device);
        f.Publisher.Start();
        device.ApplyOutput(0, 0.5f);
        f.Take();

        f.Publisher.PublishSnapshot();

        f.Take().Select(m => (m.Topic, m.Payload, m.Retain)).Should().BeEquivalentTo(
            [(ChannelTopic + "0", "0.5", true), (ChannelTopic + "1", "0", true)]);
    }

    [Fact]
    public void Publisher_DeviceBecomesConnected_PublishesZeroForEveryChannel_ButKeepsAValueAppliedFirst()
    {
        var device = Crane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();

        device.SetState(DeviceState.Connected);

        f.Take().Select(m => (m.Topic, m.Payload, m.Retain)).Should().BeEquivalentTo(
            [(ChannelTopic + "0", "0", true), (ChannelTopic + "1", "0", true)]);

        // a value that was already reported is not overwritten by a second state change to connected
        device.ApplyOutput(0, 0.5f);
        f.Take();
        device.SetState(DeviceState.Connected);
        f.Take().Where(m => m.Payload != "0").Should().BeEmpty();
    }

    [Fact]
    public void Publisher_DeviceRemoved_ClearsTheRetainedChannelTopics()
    {
        var device = ConnectedCrane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();
        device.ApplyOutput(0, 0.5f);
        f.Take();

        f.Rig.DeviceManager.Devices.Remove(device);

        f.Take().Select(m => (m.Topic, m.Payload, m.QosLevel, m.Retain)).Should().BeEquivalentTo(
            [(ChannelTopic + "0", "", 1, true), (ChannelTopic + "1", "", 1, true)]);
    }

    [Fact]
    public void Publisher_Stop_UnregistersTheObserver_AndLateValuesPublishNothing()
    {
        var device = ConnectedCrane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();
        f.Publisher.Stop();

        device.ApplyOutput(0, 0.5f);

        DeviceOutputObservers.HasObservers.Should().BeFalse();
        f.Publisher.IsEnabled.Should().BeFalse();
        f.Take().Should().BeEmpty();
    }

    [Fact]
    public void Publisher_FailingOutbox_NeverThrowsIntoThePlaybackPath()
    {
        var device = ConnectedCrane();
        var outbox = new Mock<IMqttOutbox>();
        outbox.SetupGet(o => o.IsConnected).Returns(true);
        outbox.Setup(o => o.Enqueue(It.IsAny<MqttOutgoing>())).Throws<InvalidOperationException>();
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns([device]);
        var publisher = new OutputValuePublisher(manager.Object, outbox.Object, new MqttTopics(), new MqttValuesSettings(new MemoryPreferences()), new FakeClock());
        publisher.Start();

        try
        {
            var act = () => device.ApplyOutput(0, 0.5f);

            act.Should().NotThrow();
            outbox.Verify(o => o.Enqueue(It.IsAny<MqttOutgoing>()), Times.Once);
        }
        finally
        {
            publisher.Stop();
        }
    }

    [Fact]
    public async Task Publisher_ConcurrentApply_EndsWithTheLastValueOfEveryChannel()
    {
        var device = ConnectedCrane();
        using var f = new Fixture(true, device);
        f.Publisher.Start();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(channel => Task.Run(() =>
        {
            for (var i = 1; i <= 500; i++)
            {
                device.ApplyOutput(channel, i / 1000f);
            }
        })));
        f.Rig.Clock.Advance(Interval);

        var messages = f.Take();
        for (var channel = 0; channel < 8; channel++)
        {
            messages.Last(m => m.Topic == ChannelTopic + channel).Payload.Should().Be("0.5");
        }
    }

    [Fact]
    public async Task Info_AnnouncesValues_FollowingTheSetting()
    {
        using var on = new ClientRig(rig => new OutputValuePublisher(rig.DeviceManager, rig.Queue, rig.Topics, new MqttValuesSettings(new MemoryPreferences()), rig.Clock), true, "broker", []);
        using var off = new ClientRig(
            rig => new OutputValuePublisher(rig.DeviceManager, rig.Queue, rig.Topics, new MqttValuesSettings(new MemoryPreferences()) { PublishValues = false }, rig.Clock),
            true, "broker", []);

        await on.StartAsync();
        await off.StartAsync();

        ValuesFlag(on).Should().BeTrue();
        ValuesFlag(off).Should().BeFalse();
    }

    private static bool ValuesFlag(ClientRig rig)
        => JsonDocument.Parse(rig.Transport.On("bc2/test/info").Single().Payload).RootElement.GetProperty("features").GetProperty("values").GetBoolean();

    // ---- settings and row -----------------------------------------------------------------------------------------------

    [Fact]
    public void Settings_DefaultToOn_AndArePersisted()
    {
        var preferences = new MemoryPreferences();

        new MqttValuesSettings(preferences).PublishValues.Should().BeTrue();
        new MqttValuesSettings(preferences) { PublishValues = false };
        new MqttValuesSettings(preferences).PublishValues.Should().BeFalse();
        preferences.Get("PublishValues", true, "Mqtt").Should().BeFalse();
    }

    [Fact]
    public void Row_IsAToggleInTheMqttGroup_AndRestartsTheClient()
    {
        var client = new Mock<IMqttClientService>();
        client.Setup(c => c.RestartAsync()).Returns(Task.CompletedTask);
        var settings = new MqttValuesSettings(new MemoryPreferences());
        var row = new MqttPublishValuesSettingsItem(settings, client.Object, new BrickController2.Mqtt.Localization.MqttTexts(() => System.Globalization.CultureInfo.InvariantCulture), action => action());

        row.TitleKey.Should().Be("MQTT publish values");
        row.Order.Should().Be(380);
        row.GroupId.Should().Be("MQTT");
        row.IsToggled.Should().BeTrue();

        row.IsToggled = false;
        row.IsToggled = false; // unchanged: no second restart

        settings.PublishValues.Should().BeFalse();
        client.Verify(c => c.RestartAsync(), Times.Once);
    }

    [Fact]
    public void Row_TitleAndGroupAreGerman_UnderGermanCulture()
    {
        var texts = new BrickController2.Mqtt.Localization.MqttTexts(() => System.Globalization.CultureInfo.GetCultureInfo("de"));
        var row = new MqttPublishValuesSettingsItem(new MqttValuesSettings(new MemoryPreferences()), new Mock<IMqttClientService>().Object, texts, action => action());

        row.TitleKey.Should().Be("MQTT-Werte veröffentlichen");
        row.GroupId.Should().Be("MQTT");
    }
}
