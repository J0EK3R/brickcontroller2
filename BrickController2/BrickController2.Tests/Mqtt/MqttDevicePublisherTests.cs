using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Device topics: snapshot, change-only publishing, clearing, list changes. The queue is drained directly
/// (no service), so the tests see exactly what the publishers produce.
/// </summary>
public class MqttDevicePublisherTests
{
    private const string Prefix = "bc2/test/device/mk6_aabbccddeeff/";

    private static TestDevice Crane() => new("AA:BB:CC:DD:EE:FF", name: "Crane", type: DeviceType.MK6);

    // Builds the rig without a service: only the publisher on an active queue.
    private static (ClientRig Rig, List<MqttOutgoing> Drained, System.Func<MqttOutgoing[]> Take) Create(params Device[] devices)
    {
        var rig = new ClientRig(true, "broker", devices);
        rig.Topics.SetPrefix("bc2/test");
        rig.Queue.SetActive(true);
        var drained = new List<MqttOutgoing>();
        MqttOutgoing[] Take()
        {
            var items = new List<MqttOutgoing>();
            while (rig.Queue.Reader.TryRead(out var message))
            {
                items.Add(message);
            }

            drained.AddRange(items);
            return [.. items];
        }

        return (rig, drained, Take);
    }

    [Fact]
    public void Snapshot_PublishesListAndThreeTopicsPerDevice_Retained()
    {
        var (rig, _, take) = Create(Crane());
        rig.DevicePublisher.Start();

        rig.DevicePublisher.PublishSnapshot();

        var messages = take();
        messages.Select(m => m.Topic).Should().Equal(
            "bc2/test/devices", Prefix + "info", Prefix + "type", Prefix + "state", Prefix + "battery");
        messages.Single(m => m.Topic == Prefix + "type").Payload.Should().Be("MK6");
        messages.Should().OnlyContain(m => m.Retain && m.QosLevel == 1);
        messages.Single(m => m.Topic == Prefix + "state").Payload.Should().Be("Disconnected");
        messages.Single(m => m.Topic == Prefix + "battery").Payload.Should().BeEmpty("battery text '-' is unparseable and clears the topic");
        JsonDocument.Parse(messages[0].Payload).RootElement.GetProperty("devices").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void StateAndBatteryChanges_ArePublishedOnlyWhenTheValueChanged()
    {
        var device = Crane();
        var (rig, _, take) = Create(device);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        device.SetState(DeviceState.Connected);
        device.SetState(DeviceState.Connected);
        device.Set("BatteryVoltage", "7.45");
        device.Set("BatteryVoltage", "7.45");

        take().Select(m => (m.Topic, m.Payload)).Should().Equal((Prefix + "state", "Connected"), (Prefix + "battery", "7.45"));
    }

    [Fact]
    public void UnparseableBattery_ClearsTheRetainedTopic()
    {
        var device = Crane();
        var (rig, _, take) = Create(device);
        rig.DevicePublisher.Start();
        device.Set("BatteryVoltage", "7.45");
        rig.DevicePublisher.PublishSnapshot();
        take();

        device.Set("BatteryVoltage", "-");

        var cleared = take().Should().ContainSingle().Subject;
        (cleared.Topic, cleared.Payload, cleared.Retain).Should().Be((Prefix + "battery", string.Empty, true));
    }

    [Fact]
    public void Rename_UpdatesInfoAndTheDeviceList_FirmwareOnlyInfo()
    {
        var device = Crane();
        var (rig, _, take) = Create(device);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        device.Set("Name", "Big Crane");
        var rename = take();
        rename.Select(m => m.Topic).Should().Equal(Prefix + "info", "bc2/test/devices");
        rename[0].Payload.Should().Contain("Big Crane");

        device.Set("FirmwareVersion", "1.9");
        var firmware = take().Should().ContainSingle().Subject;
        firmware.Topic.Should().Be(Prefix + "info");
        JsonDocument.Parse(firmware.Payload).RootElement.GetProperty("firmware").GetString().Should().Be("1.9");
    }

    [Fact]
    public void AddedDevice_IsPublished_RemovedDeviceIsCleared()
    {
        var (rig, _, take) = Create();
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();
        var device = Crane();

        rig.Devices.Add(device);
        var added = take();
        added.Select(m => m.Topic).Should().Equal(Prefix + "info", Prefix + "type", Prefix + "state", Prefix + "battery", "bc2/test/devices");

        rig.Devices.Remove(device);
        var removed = take();
        removed.Where(m => m.Topic.StartsWith(Prefix)).Should().HaveCount(4).And.OnlyContain(m => m.Payload == string.Empty && m.Retain);
        JsonDocument.Parse(removed.Single(m => m.Topic == "bc2/test/devices").Payload).RootElement.GetProperty("devices").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void ResetOfTheCollection_IsHandledLikeRemoveAndAdd()
    {
        var keep = Crane();
        var gone = new TestDevice("11:22:33:44:55:66", type: DeviceType.SBrick);
        var (rig, _, take) = Create(keep, gone);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        rig.Devices.Clear();
        rig.Devices.Add(keep);

        var messages = take();
        messages.Where(m => m.Topic.StartsWith("bc2/test/device/sbrick_112233445566/")).Should().HaveCount(4).And.OnlyContain(m => m.Payload == string.Empty);
        messages.Last(m => m.Topic == Prefix + "state").Payload.Should().Be("Disconnected", "the kept device is published again after the reset");
    }

    [Fact]
    public void Snapshot_RepublishesEverything_EvenWhenNothingChanged()
    {
        var (rig, _, take) = Create(Crane());
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        rig.DevicePublisher.PublishSnapshot();

        take().Should().HaveCount(5);
    }

    [Fact]
    public void AfterStop_NothingIsPublishedAnyMore()
    {
        var device = Crane();
        var (rig, _, take) = Create(device);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        rig.DevicePublisher.Stop();
        device.SetState(DeviceState.Connected);
        rig.Devices.Add(new TestDevice("11:22", type: DeviceType.SBrick));

        take().Should().BeEmpty();
    }

    [Fact]
    public void StatusPublisher_PublishesInfoWithClientIdAndLogFeature()
    {
        var (rig, _, take) = Create();
        rig.Status.Start();

        rig.Status.PublishSnapshot();

        var info = take().Should().ContainSingle().Subject;
        (info.Topic, info.QosLevel, info.Retain).Should().Be(("bc2/test/info", 1, true));
        var json = JsonDocument.Parse(info.Payload).RootElement;
        json.GetProperty("clientId").GetString().Should().Be(rig.Settings.ClientId);
        json.GetProperty("features").GetProperty("log").GetBoolean().Should().BeTrue();
    }

    private const string StoreKey = "PublishedDevices:bc2/test";
    private const string GonePrefix = "bc2/test/device/sbrick_112233445566/";

    [Fact]
    public void StoredIdOfAnAbsentDevice_IsClearedAtTheSnapshot()
    {
        var (rig, _, take) = Create(Crane());
        rig.Preferences.Set(StoreKey, "sbrick_112233445566", "Mqtt");
        rig.DevicePublisher.Start();

        rig.DevicePublisher.PublishSnapshot();

        var cleared = take().Where(m => m.Topic.StartsWith(GonePrefix)).ToList();
        cleared.Select(m => m.Topic).Should().BeEquivalentTo(GonePrefix + "state", GonePrefix + "battery", GonePrefix + "info", GonePrefix + "type");
        cleared.Should().OnlyContain(m => m.Payload == string.Empty && m.Retain && m.QosLevel == 1);
        rig.Preferences.Get(StoreKey, string.Empty, "Mqtt").Should().Be("mk6_aabbccddeeff");
    }

    [Fact]
    public void DeviceRemovedWhileTheSessionWasOff_IsClearedAfterTheNextStart()
    {
        var gone = new TestDevice("11:22:33:44:55:66", type: DeviceType.SBrick);
        var (rig, _, take) = Create(Crane(), gone);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();
        rig.DevicePublisher.Stop();

        rig.Devices.Remove(gone); // nobody listens: no clearing message exists
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();

        take().Where(m => m.Topic.StartsWith(GonePrefix)).Should().HaveCount(4).And.OnlyContain(m => m.Payload == string.Empty);
    }

    [Fact]
    public void RemovalWithADownConnection_IsRepeatedBySnapshotAfterTheQueueWasCleared()
    {
        var gone = new TestDevice("11:22:33:44:55:66", type: DeviceType.SBrick);
        var (rig, _, take) = Create(Crane(), gone);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        rig.Devices.Remove(gone);
        rig.Queue.Clear(); // what a (re)connect does with messages queued while the connection was down
        rig.DevicePublisher.PublishSnapshot();

        take().Where(m => m.Topic.StartsWith(GonePrefix)).Should().HaveCount(4);
    }

    [Fact]
    public void PresentDevices_ProduceNoClears_AndTheStoredSetSurvivesANewPublisher()
    {
        var (rig, _, take) = Create(Crane());
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take().Should().OnlyContain(m => m.Payload != string.Empty || m.Topic.EndsWith("/battery"));
        rig.Preferences.Get(StoreKey, string.Empty, "Mqtt").Should().Be("mk6_aabbccddeeff");

        // a second instance (app restart) with an empty device list clears what the first one had published
        var manager = new Moq.Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(new System.Collections.ObjectModel.ObservableCollection<Device>());
        var second = new DevicePublisher(manager.Object, rig.Queue, rig.Topics, rig.Preferences);
        second.Start();
        second.PublishSnapshot();

        take().Where(m => m.Topic.StartsWith(Prefix)).Should().HaveCount(4).And.OnlyContain(m => m.Payload == string.Empty);
    }

    [Fact]
    public void AddedDevice_IsStored_WithoutAnotherSnapshot()
    {
        var (rig, _, take) = Create();
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        rig.Devices.Add(Crane());

        rig.Preferences.Get(StoreKey, string.Empty, "Mqtt").Should().Be("mk6_aabbccddeeff");
    }

    // ---- a changed topic prefix ---------------------------------------------------------------------------------------

    private const string OldDevicePrefix = "bc2/test/device/mk6_aabbccddeeff/";

    private static void Reconnect(ClientRig rig, string prefix)
    {
        rig.DevicePublisher.Stop();
        rig.Topics.SetPrefix(prefix);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
    }

    [Fact]
    public void AfterAPrefixChange_TheRetainedTopicsOfTheOldPrefixAreClearedOnce_AndItsStatusStaysOffline()
    {
        var (rig, _, take) = Create(Crane());
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        Reconnect(rig, "bc2/new");

        var old = take().Where(m => m.Topic.StartsWith("bc2/test/")).ToList();
        old.Where(m => m.Payload == string.Empty).Select(m => m.Topic).Should().BeEquivalentTo(
            "bc2/test/devices", "bc2/test/info", "bc2/test/creations", "bc2/test/play", OldDevicePrefix + "state", OldDevicePrefix + "battery", OldDevicePrefix + "info", OldDevicePrefix + "type");
        old.Single(m => m.Topic == "bc2/test/status").Payload.Should().Be("offline");
        old.Should().OnlyContain(m => m.Retain && m.QosLevel == 1);

        rig.DevicePublisher.PublishSnapshot();
        take().Should().NotContain(m => m.Topic.StartsWith("bc2/test/"), "the old prefix is cleaned exactly once");
    }

    [Fact]
    public void TheCleanupSurvivesAnAppRestart_AndABrokerThatWasDownAtTheChange()
    {
        var (rig, _, take) = Create(Crane());
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        // prefix changed while the broker is down: no snapshot runs, the app is restarted (new publisher, same preferences)
        rig.DevicePublisher.Stop();
        rig.Topics.SetPrefix("bc2/new");
        var manager = new Moq.Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(rig.Devices);
        var restarted = new DevicePublisher(manager.Object, rig.Queue, rig.Topics, rig.Preferences);
        restarted.Start();
        take().Should().NotContain(m => m.Topic.StartsWith("bc2/test/"), "nothing is sent before a connect");

        restarted.PublishSnapshot();

        take().Where(m => m.Topic.StartsWith("bc2/test/") && m.Payload == string.Empty).Should().HaveCount(8);
    }

    [Fact]
    public void SwitchingBackToTheOldPrefix_BeforeAConnect_DeletesNothing()
    {
        var (rig, _, take) = Create(Crane());
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        rig.DevicePublisher.Stop();
        rig.Topics.SetPrefix("bc2/new");
        rig.DevicePublisher.Start(); // no connect: no snapshot
        rig.DevicePublisher.Stop();
        rig.Topics.SetPrefix("bc2/test");
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();

        var messages = take();
        messages.Should().NotContain(m => m.Topic.StartsWith("bc2/new/"), "the never-used prefix is not touched either");
        messages.Should().Contain(m => m.Topic == "bc2/test/devices" && m.Payload != string.Empty);
        messages.Where(m => m.Payload == string.Empty).Select(m => m.Topic).Should().OnlyContain(t => t.EndsWith("/battery"));
    }

    [Fact]
    public void OnlyTheIdsThisAppStored_AreClearedUnderTheOldPrefix_AndNothingFromOtherPrefixes()
    {
        var (rig, _, take) = Create(Crane());
        rig.Preferences.Set("PublishedDevices:bc2/test", "mk6_aabbccddeeff\nsbrick_112233445566", "Mqtt");
        rig.Preferences.Set("PublishedPrefixes", "bc2/test", "Mqtt");
        rig.Topics.SetPrefix("bc2/new");
        rig.DevicePublisher.Start();

        rig.DevicePublisher.PublishSnapshot();

        var cleared = take().Where(m => m.Topic.StartsWith("bc2/test/") && m.Payload == string.Empty).Select(m => m.Topic).ToList();
        cleared.Should().Contain("bc2/test/device/sbrick_112233445566/state").And.Contain(OldDevicePrefix + "state");
        cleared.Should().HaveCount(2 * 4 + 4).And.OnlyContain(t => t.StartsWith("bc2/test/"));
        rig.Preferences.Get("PublishedPrefixes", string.Empty, "Mqtt").Should().Be("bc2/new");
        rig.Preferences.Get("PublishedDevices:bc2/test", string.Empty, "Mqtt").Should().BeEmpty();
    }

    [Fact]
    public async Task EventsFromOtherThreads_AreHandledSafely()
    {
        var device = Crane();
        var (rig, _, take) = Create(device);
        rig.DevicePublisher.Start();
        rig.DevicePublisher.PublishSnapshot();
        take();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 50; n++)
            {
                device.Set("BatteryVoltage", $"{i}.{n}");
            }
        })));

        take().Should().NotBeEmpty().And.OnlyContain(m => m.Topic == Prefix + "battery");
    }
}
