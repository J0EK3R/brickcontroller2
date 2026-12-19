// Creation info over MQTT: profile input detection, P/creations and P/play publisher, payload formats.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using BrickController2.CreationManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Control;
using BrickController2.Mqtt.Play;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Moq;
using Xunit;
using static BrickController2.Tests.Mqtt.PlayBuilders;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Which codes of a profile the MQTT controller can drive.
/// </summary>
public class PlayProfileInputsTests
{
    private const InputDeviceEventType Axis = InputDeviceEventType.Axis;
    private const InputDeviceEventType Button = InputDeviceEventType.Button;

    [Fact]
    public void NoProfile_HasNoInputs()
    {
        var (axes, buttons) = PlayProfileInputs.From(null);

        axes.Should().BeEmpty();
        buttons.Should().BeEmpty();
    }

    [Fact]
    public void AxesAndButtons_AreSplitByType_SortedAndDistinct()
    {
        var profile = Profile("p", (Axis, "y", ""), (Axis, "x", ""), (Axis, "x", "MQTT 1"), (Button, "b", ""), (Button, "a", "MQTT 1"), (Button, "b", "MQTT 1"));

        var (axes, buttons) = PlayProfileInputs.From(profile);

        axes.Should().Equal("x", "y");
        buttons.Should().Equal("a", "b");
    }

    [Fact]
    public void EventsOfAnotherSpecificController_AreNotOffered()
    {
        var profile = Profile("p", (Axis, "x", "Gamepad 1"), (Axis, "y", ""), (Button, "a", "Gamepad 2"), (Button, "b", "MQTT 1"));

        var (axes, buttons) = PlayProfileInputs.From(profile);

        axes.Should().Equal("y");
        buttons.Should().Equal("b");
    }

    [Fact]
    public void InvalidCodes_AreSkipped()
    {
        var profile = Profile("p", (Axis, "", ""), (Axis, "has space", ""), (Axis, new string('a', 33), ""), (Axis, "A.Plus-1_x", ""), (Button, "a/b", ""));

        var (axes, buttons) = PlayProfileInputs.From(profile);

        axes.Should().Equal("A.Plus-1_x");
        buttons.Should().BeEmpty();
    }

    [Fact]
    public void TheResult_IsCappedAtThirtyTwoPerKind()
    {
        var profile = Profile("p", [.. Enumerable.Range(0, 40).Select(i => (Axis, $"a{i:00}", ""))]);

        PlayProfileInputs.From(profile).Axes.Should().HaveCount(PlayProfileInputs.MaxCodes);
    }
}

/// <summary>
/// The payloads of the creations and play topics.
/// </summary>
public class MqttPlayPayloadsTests
{
    [Fact]
    public void Creations_ListsNamesAndProfiles()
    {
        var json = MqttPayloads.Creations([("Crane", ["Default", "Slow"]), ("Car", [])]);

        json.Should().Be("{\"payloadVersion\":1,\"creations\":[{\"name\":\"Crane\",\"profiles\":[\"Default\",\"Slow\"]},{\"name\":\"Car\",\"profiles\":[]}]}");
    }

    [Fact]
    public void Creations_AreCapped()
    {
        var many = Enumerable.Range(0, MqttPayloads.MaxCreations + 5).Select(i => ($"c{i}", (IReadOnlyList<string>)[.. Enumerable.Range(0, MqttPayloads.MaxProfiles + 5).Select(p => $"p{p}")]));

        var root = JsonDocument.Parse(MqttPayloads.Creations(many)).RootElement.GetProperty("creations");

        root.GetArrayLength().Should().Be(MqttPayloads.MaxCreations);
        root[0].GetProperty("profiles").GetArrayLength().Should().Be(MqttPayloads.MaxProfiles);
    }

    [Fact]
    public void Play_Active_AndInactive()
    {
        MqttPayloads.Play(FakePlaySource.Play("Crane", "Slow", ["x", "y"], ["a"]))
            .Should().Be("{\"payloadVersion\":1,\"active\":true,\"creation\":\"Crane\",\"profile\":\"Slow\",\"axes\":[\"x\",\"y\"],\"buttons\":[\"a\"]}");
        MqttPayloads.Play(null).Should().Be("{\"payloadVersion\":1,\"active\":false}");
    }

    [Fact]
    public void Topics_AreBelowThePrefix()
    {
        var topics = MqttTopics.ForPrefix("bc2/pc");

        topics.Creations.Should().Be("bc2/pc/creations");
        topics.Play.Should().Be("bc2/pc/play");
    }

    [Fact]
    public void AppInfo_AnnouncesTheHoldLimit_OnlyWhenGiven()
    {
        var with = JsonDocument.Parse(MqttPayloads.AppInfo("1", "windows", "id", DateTimeOffset.UnixEpoch, true, null, 20)).RootElement.GetProperty("features");
        var without = JsonDocument.Parse(MqttPayloads.AppInfo("1", "windows", "id", DateTimeOffset.UnixEpoch, true)).RootElement.GetProperty("features");

        with.GetProperty("holdMaxSeconds").GetInt32().Should().Be(20);
        without.TryGetProperty("holdMaxSeconds", out _).Should().BeFalse();
    }
}

/// <summary>
/// The publisher of P/creations and P/play (fake outbox).
/// </summary>
public class MqttPlayInfoPublisherTests
{
    private const string Creations = "bc2/test/creations";
    private const string Play = "bc2/test/play";

    private sealed class Rig
    {
        public Rig(bool control = true)
        {
            Clients = new ClientRig(true, "broker");
            Clients.Topics.SetPrefix("bc2/test");
            Clients.Queue.SetActive(true);
            Control = new MqttControlSettings(new MemoryPreferences()) { AllowControl = control };
            var manager = new Mock<ICreationManager>();
            manager.SetupGet(m => m.Creations).Returns(CreationList);
            Publisher = new PlayInfoPublisher(Clients.Queue, Clients.Topics, Control, Source, manager.Object, Clients.Clock);
        }

        public ClientRig Clients { get; }
        public MqttControlSettings Control { get; }
        public FakePlaySource Source { get; } = new();
        public ObservableCollection<Creation> CreationList { get; } = [CreationOf("Crane", "Default", "Slow")];
        public PlayInfoPublisher Publisher { get; }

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

        // lets the debounce pass
        public MqttOutgoing[] SettleAndTake()
        {
            Clients.Clock.Advance(PlayInfoPublisher.Debounce + TimeSpan.FromMilliseconds(10));
            return Take();
        }

        private static Creation CreationOf(string name, params string[] profiles)
            => PlayBuilders.Creation(name, [.. profiles.Select(p => Profile(p))]);
    }

    [Fact]
    public void Snapshot_PublishesCreationsAndPlay_RetainedQos1()
    {
        var rig = new Rig();

        var messages = rig.Snapshot();

        messages.Select(m => m.Topic).Should().Equal(Creations, Play);
        messages.Should().OnlyContain(m => m.Retain && m.QosLevel == 1);
        messages[0].Payload.Should().Contain("\"name\":\"Crane\"").And.Contain("\"Slow\"");
        messages[1].Payload.Should().Be("{\"payloadVersion\":1,\"active\":false}");
    }

    [Fact]
    public void ControlOff_PublishesNothing_AndClearsBothTopics_AndAttachesNoHandler()
    {
        var rig = new Rig(control: false);

        var messages = rig.Snapshot();

        messages.Select(m => (m.Topic, m.Payload, m.Retain)).Should().Equal((Creations, string.Empty, true), (Play, string.Empty, true));
        rig.Source.Handlers.Should().Be(0);
        rig.CreationList.Add(Profileless("New"));
        rig.Take().Should().BeEmpty();
    }

    [Fact]
    public void APlayChange_PublishesPlayAndCreations_AfterTheDebounce()
    {
        var rig = new Rig();
        rig.Snapshot();

        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], ["a"]));
        rig.Take().Should().BeEmpty("debounced");
        var messages = rig.SettleAndTake();

        messages.Should().ContainSingle().Which.Topic.Should().Be(Play, "the creation list did not change");
        messages[0].Payload.Should().Contain("\"active\":true").And.Contain("\"profile\":\"Slow\"");
    }

    [Fact]
    public void SeveralChangesInARow_GiveOneMessage_AndAnEndGivesInactive()
    {
        var rig = new Rig();
        rig.Snapshot();

        rig.Source.Set(FakePlaySource.Play("Crane", "Default", ["x"], []));
        rig.Clients.Clock.Advance(TimeSpan.FromMilliseconds(100));
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.Clients.Clock.Advance(TimeSpan.FromMilliseconds(100));
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x", "y"], []));
        var messages = rig.SettleAndTake();

        messages.Should().ContainSingle().Which.Payload.Should().Contain("\"y\"");

        rig.Source.Set(null);
        rig.SettleAndTake().Should().ContainSingle().Which.Payload.Should().Be("{\"payloadVersion\":1,\"active\":false}");
    }

    [Fact]
    public void AnUnchangedPayload_IsNotPublishedAgain()
    {
        var rig = new Rig();
        rig.Snapshot();

        rig.Source.Set(null);

        rig.SettleAndTake().Should().BeEmpty();
    }

    [Fact]
    public void ACreationListChange_PublishesCreations_AtOnce()
    {
        var rig = new Rig();
        rig.Snapshot();

        rig.CreationList.Add(Profileless("Car"));

        var message = rig.Take().Should().ContainSingle().Subject;
        message.Topic.Should().Be(Creations);
        message.Payload.Should().Contain("\"Car\"");
    }

    [Fact]
    public void ARename_IsPickedUpByTheNextPlayChange()
    {
        var rig = new Rig();
        rig.Snapshot();
        rig.CreationList[0].Name = "Big Crane";
        rig.Take().Should().BeEmpty("a rename raises no collection event");

        rig.Source.Set(null);

        rig.SettleAndTake().Select(m => m.Topic).Should().Equal(Creations);
    }

    [Fact]
    public void ARefreshSnapshot_RepublishesEverything()
    {
        var rig = new Rig();
        rig.Snapshot();

        rig.Publisher.PublishSnapshot();

        rig.Take().Select(m => m.Topic).Should().Equal(Creations, Play);
    }

    [Fact]
    public void AfterStop_NothingIsPublished_AndTheHandlersAreGone()
    {
        var rig = new Rig();
        rig.Snapshot();

        rig.Publisher.Stop();
        rig.Source.Set(FakePlaySource.Play("Crane", "Slow", ["x"], []));
        rig.CreationList.Add(Profileless("Car"));
        rig.Publisher.PublishSnapshot();

        rig.Source.Handlers.Should().Be(0);
        rig.SettleAndTake().Should().BeEmpty();
    }

    private static Creation Profileless(string name) => PlayBuilders.Creation(name);
}

/// <summary>
/// The production source on top of the core registry.
/// </summary>
// the registry is static: classes that use it run one after the other
[Collection("ActivePlayLogics")]
public class ActivePlayLogicsPlayInfoSourceTests
{
    [Fact]
    public void Current_FollowsTheRegistry_AndChangedIsRaised()
    {
        var source = new ActivePlayLogicsPlayInfoSource();
        var profile = Profile("Slow", (InputDeviceEventType.Axis, "x", ""), (InputDeviceEventType.Button, "a", "MQTT 1"));
        var creation = PlayBuilders.Creation("Crane", profile);
        var playLogic = new Mock<BrickController2.BusinessLogic.IPlayLogic>();
        playLogic.SetupGet(p => p.Creation).Returns(creation);
        playLogic.SetupGet(p => p.ActiveProfile).Returns(profile);
        var changes = 0;
        void Handler() => changes++;
        source.Changed += Handler;
        try
        {
            source.Current.Should().BeNull();

            var registration = BrickController2.BusinessLogic.ActivePlayLogics.Register(playLogic.Object);
            var current = source.Current!;
            registration.Dispose();

            current.Creation.Should().Be("Crane");
            current.Profile.Should().Be("Slow");
            current.Axes.Should().Equal("x");
            current.Buttons.Should().Equal("a");
            changes.Should().Be(2);
            source.Current.Should().BeNull();
        }
        finally
        {
            source.Changed -= Handler;
        }
    }

    [Fact]
    public void APlaybackWithoutCreation_IsNotReported()
    {
        var source = new ActivePlayLogicsPlayInfoSource();
        using var registration = BrickController2.BusinessLogic.ActivePlayLogics.Register(new Mock<BrickController2.BusinessLogic.IPlayLogic>().Object);

        source.Current.Should().BeNull();
    }
}
