// Home Assistant entities of the played profile: golden config JSON and the lifecycle of the play node (fake outbox, fake clock).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// The config documents.
/// </summary>
public class MqttDiscoveryPlayPayloadsTests
{
    private static DiscoveryContext Context(bool control = true, int hold = 10, bool play = true)
        => new("homeassistant", "bc2/pc-1", "bc2_abcd1234", "1.2.3", true, control, hold,
            play ? FakePlaySource.Play("Crane", "Slow", ["x", "y"], ["a"]) : null);

    [Fact]
    public void AppConfig_HasTheActiveCreationSensor_OnlyWithControl()
    {
        var with = JsonDocument.Parse(DiscoveryPayloads.App(Context())).RootElement.GetProperty("cmps").GetProperty("creation");
        var without = JsonDocument.Parse(DiscoveryPayloads.App(Context(control: false))).RootElement.GetProperty("cmps");

        with.GetProperty("name").GetString().Should().Be("Active creation");
        with.GetProperty("state_topic").GetString().Should().Be("bc2/pc-1/play");
        with.GetProperty("json_attributes_topic").GetString().Should().Be("bc2/pc-1/play");
        with.GetProperty("value_template").GetString().Should().Be("{{ value_json.creation if value_json.active else 'none' }}");
        with.GetProperty("availability_topic").GetString().Should().Be("bc2/pc-1/status");
        without.TryGetProperty("creation", out _).Should().BeFalse();
    }

    [Fact]
    public void PlayConfig_GoldenJson()
    {
        var json = DiscoveryPayloads.PlayDevice(Context(hold: 20));

        json.Should().Be(
            "{\"dev\":{\"ids\":[\"bc2_abcd1234_play\"],\"name\":\"Active profile\",\"mf\":\"BrickController2\",\"mdl\":\"BrickController2 app\",\"sw\":\"1.2.3\",\"via_device\":\"bc2_abcd1234\"}," +
            "\"o\":{\"name\":\"BrickController2\",\"sw\":\"1.2.3\",\"url\":\"https://github.com/vicocz/brickcontroller2\"},\"qos\":1,\"cmps\":{" +
            Number("x") + "," + Number("y") + "," +
            Button("tap_a", "a tap", "a", "0.2") + "," + Button("hold_a", "a hold 20 s", "a", "20") + "}}");
    }

    private static string Avail => "\"availability_topic\":\"bc2/pc-1/status\",\"payload_available\":\"online\",\"payload_not_available\":\"offline\"";

    private static string Number(string code)
        => $"\"axis_{code}\":{{\"p\":\"number\",\"unique_id\":\"bc2_abcd1234_play_axis_{code}\",\"name\":\"{code} for 20 s\",{Avail}," +
           $"\"command_topic\":\"bc2/pc-1/input/1/axis/{code}/hold\",\"command_template\":\"{{\\\"value\\\": {{{{ value }}}}, \\\"seconds\\\": 20}}\"," +
           "\"min\":-1,\"max\":1,\"step\":0.05,\"mode\":\"slider\",\"optimistic\":true}";

    private static string Button(string key, string name, string code, string seconds)
        => $"\"{key}\":{{\"p\":\"button\",\"unique_id\":\"bc2_abcd1234_play_{key}\",\"name\":\"{name}\",{Avail}," +
           $"\"command_topic\":\"bc2/pc-1/input/1/button/{code}/hold\",\"payload_press\":\"{{\\\"value\\\":1,\\\"seconds\\\":{seconds}}}\"}}";

    [Fact]
    public void TheCommandTemplate_RendersAValidHoldPayload()
    {
        var number = JsonDocument.Parse(DiscoveryPayloads.PlayDevice(Context())).RootElement.GetProperty("cmps").GetProperty("axis_x");
        var template = number.GetProperty("command_template").GetString()!;

        var rendered = template.Replace("{{ value }}", "0.8");

        var parsed = BrickController2.Mqtt.Control.MqttControlParser.Parse("bc2/pc-1", "bc2/pc-1/input/1/axis/x/hold", rendered);
        parsed.IsHold.Should().BeTrue();
        parsed.Value.Should().Be(0.8f);
        parsed.HoldSeconds.Should().Be(10);
    }

    [Fact]
    public void ThePayloadPress_IsAValidHoldPayload()
    {
        var press = JsonDocument.Parse(DiscoveryPayloads.PlayDevice(Context())).RootElement.GetProperty("cmps").GetProperty("tap_a").GetProperty("payload_press").GetString()!;

        var parsed = BrickController2.Mqtt.Control.MqttControlParser.Parse("bc2/pc-1", "bc2/pc-1/input/1/button/a/hold", press);

        parsed.IsHold.Should().BeTrue();
        parsed.HoldSeconds.Should().Be(0.2);
        parsed.Value.Should().Be(1f);
    }

    [Fact]
    public void HasPlayNode_NeedsControlPlayAndAtLeastOneCode()
    {
        DiscoveryPayloads.HasPlayNode(Context()).Should().BeTrue();
        DiscoveryPayloads.HasPlayNode(Context(control: false)).Should().BeFalse();
        DiscoveryPayloads.HasPlayNode(Context(play: false)).Should().BeFalse();
        DiscoveryPayloads.HasPlayNode(Context() with { Play = FakePlaySource.Play("C", "P", [], []) }).Should().BeFalse();
    }

    [Fact]
    public void TheSignature_ChangesWithCodesAndDuration()
    {
        var baseline = DiscoveryPayloads.PlaySignature(Context());

        DiscoveryPayloads.PlaySignature(Context()).Should().Be(baseline);
        DiscoveryPayloads.PlaySignature(Context(hold: 20)).Should().NotBe(baseline);
        DiscoveryPayloads.PlaySignature(Context() with { Play = FakePlaySource.Play("Crane", "Slow", ["x"], ["a"]) }).Should().NotBe(baseline);
        DiscoveryPayloads.PlaySignature(Context() with { Play = FakePlaySource.Play("Other", "Other", ["x", "y"], ["a"]) }).Should().Be(baseline, "names are not part of the entities");
    }
}

/// <summary>
/// The lifecycle of the play node in the publisher.
/// </summary>
public class MqttDiscoveryPlayNodeTests
{
    private const string PlayNode = "homeassistant/device/bc2_abcd1234_play/config";

    private sealed class Rig
    {
        public Rig(bool control = true, bool discovery = true)
        {
            Clients = new ClientRig(true, "broker");
            Clients.Topics.SetPrefix("bc2/test");
            Clients.Queue.SetActive(true);
            Preferences = new MemoryPreferences();
            Settings = new MqttDiscoverySettings(Preferences);
            Preferences.Set("DiscoveryInstanceId", "bc2_abcd1234", "Mqtt");
            Settings.Enabled = discovery;
            Control = new MqttControlSettings(Preferences) { AllowControl = control };
            Create();
        }

        public ClientRig Clients { get; }
        public MemoryPreferences Preferences { get; }
        public MqttDiscoverySettings Settings { get; }
        public MqttControlSettings Control { get; }
        public FakePlaySource Source { get; } = new();
        public DiscoveryPublisher Publisher { get; private set; } = null!;

        public DiscoveryPublisher Create()
            => Publisher = new DiscoveryPublisher(
                Clients.DeviceManager, Clients.Queue, Clients.Topics, Preferences, Settings, new FakeMqttEnvironment(), Clients.Clock,
                new MqttValuesSettings(Preferences), Control, Source);

        public MqttOutgoing[] Take()
        {
            var items = new List<MqttOutgoing>();
            while (Clients.Queue.Reader.TryRead(out var message))
            {
                items.Add(message);
            }

            return [.. items];
        }

        public MqttOutgoing[] Snapshot()
        {
            Publisher.Start();
            Publisher.PublishSnapshot();
            return Take();
        }

        public MqttOutgoing[] SettleAndTake()
        {
            Clients.Clock.Advance(DiscoveryPublisher.PlayDebounce + TimeSpan.FromMilliseconds(10));
            return Take();
        }
    }

    [Fact]
    public void Snapshot_WithoutPlay_HasNoPlayNode()
    {
        var rig = new Rig();

        rig.Snapshot().Select(m => m.Topic).Should().NotContain(PlayNode);
    }

    [Fact]
    public void Snapshot_WhilePlaying_PublishesThePlayNode()
    {
        var rig = new Rig();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], ["a"]));

        var messages = rig.Snapshot();

        messages.Should().Contain(m => m.Topic == PlayNode && m.Payload.Contains("axis_x") && m.Retain && m.QosLevel == 1);
    }

    [Fact]
    public void PlayStart_PublishesTheNode_AfterTheDebounce()
    {
        var rig = new Rig();
        rig.Snapshot();

        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], ["a"]));
        rig.Take().Should().BeEmpty();
        var messages = rig.SettleAndTake();

        var message = messages.Should().ContainSingle().Subject;
        message.Topic.Should().Be(PlayNode);
        message.Payload.Should().Contain("\"name\":\"x for 10 s\"").And.Contain("\"a tap\"").And.Contain("\"a hold 10 s\"");
    }

    [Fact]
    public void ACodeSetChange_ClearsTheNodeFirst_ThenPublishesTheNewOne()
    {
        var rig = new Rig();
        rig.Snapshot();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], ["a"]));
        rig.SettleAndTake();

        rig.Source.Set(FakePlaySource.Play("Crane", "Fast", ["x", "y"], []));
        var messages = rig.SettleAndTake();

        messages.Select(m => m.Payload.Length == 0).Should().Equal(true, false);
        messages.Should().OnlyContain(m => m.Topic == PlayNode && m.Retain);
        messages[1].Payload.Should().Contain("axis_y").And.NotContain("tap_a");
    }

    [Fact]
    public void AnUnchangedCodeSet_PublishesNothing_EvenWithAnotherProfileName()
    {
        var rig = new Rig();
        rig.Snapshot();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], ["a"]));
        rig.SettleAndTake();

        rig.Source.Set(FakePlaySource.Play("Crane", "Other", ["x"], ["a"]));

        rig.SettleAndTake().Should().BeEmpty();
    }

    [Fact]
    public void PlayEnd_ClearsTheNode_AndAProfileWithoutCodesToo()
    {
        var rig = new Rig();
        rig.Snapshot();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.SettleAndTake();

        rig.Source.Set(null);
        var ended = rig.SettleAndTake().Should().ContainSingle().Subject;
        (ended.Topic, ended.Payload, ended.Retain).Should().Be((PlayNode, string.Empty, true));

        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.SettleAndTake();
        rig.Source.Set(FakePlaySource.Play("Crane", "Empty", [], []));
        rig.SettleAndTake().Should().ContainSingle().Which.Payload.Should().BeEmpty();
    }

    [Fact]
    public void ControlOff_NeverPublishesAPlayNode_AndAttachesNoHandler()
    {
        var rig = new Rig(control: false);
        rig.Snapshot();
        rig.Source.Handlers.Should().Be(0);

        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));

        rig.SettleAndTake().Should().BeEmpty();
    }

    [Fact]
    public void DiscoveryOff_PublishesNothing_AndAttachesNoHandler()
    {
        var rig = new Rig(discovery: false);
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.Snapshot();

        rig.Source.Handlers.Should().Be(0);
        rig.Take().Should().BeEmpty();
    }

    [Fact]
    public void TheStoredNode_IsClearedByTheNextSession_WhenNothingIsPlayedAnyMore()
    {
        var rig = new Rig();
        rig.Snapshot();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.SettleAndTake();
        rig.Publisher.Stop();

        rig.Source.Set(null); // a crash or a stop before the clear could be sent
        rig.Create();
        var messages = rig.Snapshot();

        messages.Should().Contain(m => m.Topic == PlayNode && m.Payload.Length == 0);
    }

    [Fact]
    public void ControlSwitchedOff_ClearsTheStoredNode_AtTheNextSession()
    {
        var rig = new Rig();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.Snapshot();
        rig.Publisher.Stop();

        rig.Control.AllowControl = false;
        rig.Create();
        var messages = rig.Snapshot();

        messages.Should().Contain(m => m.Topic == PlayNode && m.Payload.Length == 0);
        messages.Should().NotContain(m => m.Topic == PlayNode && m.Payload.Length > 0);
    }

    [Fact]
    public void AHaRestart_RepublishesTheCurrentNode()
    {
        var rig = new Rig();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.Snapshot();

        rig.Publisher.PublishSnapshot();

        rig.Take().Should().Contain(m => m.Topic == PlayNode && m.Payload.Contains("axis_x"));
    }

    [Fact]
    public void ADifferentMaxHold_RepublishesTheNode_AtTheNextSession()
    {
        var rig = new Rig();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.Snapshot();
        rig.Publisher.Stop();

        rig.Control.MaxHoldSeconds = 30;
        rig.Create();
        var messages = rig.Snapshot();

        messages.Where(m => m.Topic == PlayNode).Select(m => m.Payload.Length == 0).Should().Equal(true, false);
        messages.Last(m => m.Topic == PlayNode).Payload.Should().Contain("x for 30 s");
    }
}
