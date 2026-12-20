// Home Assistant discovery: settings, rows, payload structure and the publisher (fake outbox, no broker).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Settings, rows and payload structure of the discovery.
/// </summary>
public class MqttDiscoveryPayloadsTests
{
    private static DiscoveryContext Context(bool values = true, bool control = true)
        => new("homeassistant", "bc2/pc-1", "bc2_abcd1234", "1.2.3", values, control);

    private static TestDevice Crane(int channels = 2) => new("AA:BB:CC:DD:EE:FF", channels, "Crane", DeviceType.MK6);

    private static JsonElement Components(string json) => JsonDocument.Parse(json).RootElement.GetProperty("cmps");

    [Fact]
    public void Settings_Defaults_AndStableInstanceId()
    {
        var settings = new MqttDiscoverySettings(new MemoryPreferences());

        settings.Enabled.Should().BeTrue();
        settings.Prefix.Should().Be("homeassistant");
        var id = settings.InstanceId;
        id.Should().MatchRegex("^bc2_[0-9a-f]{8}$");
        settings.InstanceId.Should().Be(id);

        settings.Prefix = "ha/";
        settings.Prefix.Should().Be("ha");
        settings.Prefix = string.Empty;
        settings.Prefix.Should().Be("homeassistant");
    }

    [Fact]
    public void AppConfig_HasDeviceOriginAndTheSixComponents()
    {
        var json = DiscoveryPayloads.App(Context());
        var root = JsonDocument.Parse(json).RootElement;

        root.GetProperty("dev").GetProperty("ids")[0].GetString().Should().Be("bc2_abcd1234");
        root.GetProperty("dev").GetProperty("name").GetString().Should().Be("pc-1");
        root.GetProperty("o").GetProperty("name").GetString().Should().Be("BrickController2");
        root.GetProperty("cmps").EnumerateObject().Select(p => p.Name).Should().Equal("online", "version", "devices", "stop_all", "refresh", "creation");
        var components = Components(json);
        components.GetProperty("online").TryGetProperty("availability_topic", out _).Should().BeFalse("the online sensor must work while the app is offline");
        components.GetProperty("online").GetProperty("state_topic").GetString().Should().Be("bc2/pc-1/status");
        components.GetProperty("stop_all").GetProperty("command_topic").GetString().Should().Be("bc2/pc-1/cmd/stop_all");
        components.GetProperty("refresh").GetProperty("command_topic").GetString().Should().Be("bc2/pc-1/cmd/refresh");
        components.GetProperty("version").GetProperty("availability_topic").GetString().Should().Be("bc2/pc-1/status");
    }

    [Fact]
    public void AppConfig_WithoutControl_HasNoButtons()
    {
        Components(DiscoveryPayloads.App(Context(control: false))).EnumerateObject().Select(p => p.Name)
            .Should().Equal("online", "version", "devices");
    }

    [Fact]
    public void DeviceConfig_HasConnectedStateBatteryAndChannels()
    {
        var device = Crane();
        device.Set("FirmwareVersion", "1.9");
        var json = DiscoveryPayloads.Device(Context(), device);
        var root = JsonDocument.Parse(json).RootElement;

        var dev = root.GetProperty("dev");
        dev.GetProperty("ids")[0].GetString().Should().Be("bc2_abcd1234_mk6_aabbccddeeff");
        dev.GetProperty("name").GetString().Should().Be("Crane");
        dev.GetProperty("mdl").GetString().Should().Be("MK 6.0");
        dev.GetProperty("mf").GetString().Should().Be("Mould King");
        dev.GetProperty("sw").GetString().Should().Be("1.9");
        dev.TryGetProperty("hw", out _).Should().BeFalse("an empty hardware version is omitted");
        dev.GetProperty("via_device").GetString().Should().Be("bc2_abcd1234");

        root.GetProperty("cmps").EnumerateObject().Select(p => p.Name).Should().Equal("connected", "state", "type", "battery", "ch0", "ch1");
        var components = Components(json);
        components.GetProperty("battery").GetProperty("unit_of_measurement").GetString().Should().Be("V");
        components.GetProperty("battery").GetProperty("device_class").GetString().Should().Be("voltage");
        components.GetProperty("ch1").GetProperty("state_topic").GetString().Should().Be("bc2/pc-1/device/mk6_aabbccddeeff/channel/1");
        components.GetProperty("ch1").GetProperty("name").GetString().Should().Be("Channel 2");
        components.GetProperty("ch0").TryGetProperty("enabled_by_default", out _).Should().BeFalse("channel sensors are enabled by default in Home Assistant");
        components.GetProperty("type").GetProperty("state_topic").GetString().Should().Be("bc2/pc-1/device/mk6_aabbccddeeff/type");
        components.GetProperty("type").GetProperty("entity_category").GetString().Should().Be("diagnostic");
        components.GetProperty("state").GetProperty("options").GetArrayLength().Should().Be(5);
    }

    [Fact]
    public void DeviceConfig_WithoutValues_HasNoChannels()
    {
        Components(DiscoveryPayloads.Device(Context(values: false), Crane())).EnumerateObject().Select(p => p.Name)
            .Should().Equal("connected", "state", "type", "battery");
    }

    [Fact]
    public void Configs_HaveUniqueIds_ThatAreUniqueAcrossNodes_AndOnlyKnownTopics()
    {
        var context = Context();
        var other = new TestDevice("11:22:33:44:55:66", 1, "Other", DeviceType.SBrick);
        var configs = new[] { DiscoveryPayloads.App(context), DiscoveryPayloads.Device(context, Crane()), DiscoveryPayloads.Device(context, other) };

        var ids = configs.SelectMany(c => Components(c).EnumerateObject().Select(p => p.Value.GetProperty("unique_id").GetString()!)).ToList();
        ids.Should().OnlyHaveUniqueItems();
        foreach (var config in configs)
        {
            foreach (var component in Components(config).EnumerateObject())
            {
                component.Value.GetProperty("p").GetString().Should().NotBeNullOrEmpty();
                foreach (var topicKey in new[] { "state_topic", "command_topic", "availability_topic" })
                {
                    if (component.Value.TryGetProperty(topicKey, out var topic))
                    {
                        topic.GetString().Should().StartWith("bc2/pc-1/");
                    }
                }
            }
        }
    }

    [Fact]
    public void Signature_ChangesWithTheComponentSet_AndTopicHelpers()
    {
        DiscoveryPayloads.Signature(Context(true, false)).Should().Be("v1c0t1");
        DiscoveryPayloads.Signature(Context(false, true)).Should().Be("v0c1t1");
        DiscoveryPayloads.ConfigTopic("homeassistant", "n1").Should().Be("homeassistant/device/n1/config");
        DiscoveryPayloads.AppDeviceName("home/lego").Should().Be("BrickController2");
    }
}

/// <summary>
/// The settings rows and their texts.
/// </summary>
public class MqttDiscoverySettingsItemTests
{
    private readonly Mock<IMqttClientService> _client = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<ITranslationService> _translation = new();
    private readonly MqttDiscoverySettings _settings = new(new MemoryPreferences());

    public MqttDiscoverySettingsItemTests()
    {
        _translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(k => k);
        _client.SetupGet(c => c.Status).Returns(new MqttStatus(MqttState.Stopped));
        _client.Setup(c => c.RestartAsync()).Returns(Task.CompletedTask);
    }

    private static MqttTexts Texts => new(() => System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void ToggleRow_IsOnByDefault_AndRestartsTheClient()
    {
        var row = new MqttDiscoverySettingsItem(_settings, _client.Object, Texts, a => a());

        row.TitleKey.Should().Be("MQTT Home Assistant discovery");
        row.Order.Should().Be(385);
        row.IsToggled.Should().BeTrue();
        row.IsToggled = false;
        _settings.Enabled.Should().BeFalse();
        _client.Verify(c => c.RestartAsync(), Times.Once);
        row.IsToggled = false;
        _client.Verify(c => c.RestartAsync(), Times.Once);
    }

    [Fact]
    public async Task PrefixRow_ValidatesAndStores_AndEmptyRestoresTheDefault()
    {
        var row = new MqttDiscoveryPrefixSettingsItem(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        row.Order.Should().Be(386);
        row.Value.Should().Be("homeassistant");

        Answer("ha");
        await row.OnPressedAsync();
        _settings.Prefix.Should().Be("ha");

        Answer("bad/#");
        await row.OnPressedAsync();
        _settings.Prefix.Should().Be("ha");

        Answer(string.Empty);
        await row.OnPressedAsync();
        _settings.Prefix.Should().Be("homeassistant");
        _client.Verify(c => c.RestartAsync(), Times.Exactly(2));
    }

    private void Answer(string text)
        => _dialogs.Setup(d => d.ShowInputDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<KeyboardType>(), It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InputDialogResult(true, text));
}

/// <summary>
/// The publisher: snapshot, change handling, clearing, birth message.
/// </summary>
public class MqttDiscoveryPublisherTests
{
    private const string App = "homeassistant/device/bc2_abcd1234/config";
    private const string Crane = "homeassistant/device/bc2_abcd1234_mk6_aabbccddeeff/config";

    private sealed class Rig
    {
        public Rig(bool enabled = true, bool values = true, bool control = true, params Device[] devices)
        {
            Clients = new ClientRig(true, "broker", devices);
            Clients.Topics.SetPrefix("bc2/test");
            Clients.Queue.SetActive(true);
            Preferences = new MemoryPreferences();
            Settings = new MqttDiscoverySettings(Preferences);
            Preferences.Set("DiscoveryInstanceId", "bc2_abcd1234", "Mqtt");
            Settings.Enabled = enabled;
            Values = new MqttValuesSettings(Preferences) { PublishValues = values };
            Control = new MqttControlSettings(Preferences) { AllowControl = control };
            Publisher = Create();
        }

        public ClientRig Clients { get; }
        public MemoryPreferences Preferences { get; }
        public MqttDiscoverySettings Settings { get; }
        public MqttValuesSettings Values { get; }
        public MqttControlSettings Control { get; }
        public DiscoveryPublisher Publisher { get; private set; }

        // A new publisher on the same storage (what the next session sees).
        public DiscoveryPublisher Create()
            => Publisher = new DiscoveryPublisher(
                Clients.DeviceManager, Clients.Queue, Clients.Topics, Preferences, Settings, new FakeMqttEnvironment(), Clients.Clock, Values, Control);

        public MqttOutgoing[] Take()
        {
            var items = new List<MqttOutgoing>();
            while (Clients.Queue.Reader.TryRead(out var message))
            {
                items.Add(message);
            }

            return [.. items];
        }

        // The next session: a new publisher on the same storage, started and asked for its snapshot.
        public MqttOutgoing[] Restart()
        {
            Create();
            return Snapshot();
        }

        public MqttOutgoing[] Snapshot()
        {
            Publisher.Start();
            Publisher.PublishSnapshot();
            return Take();
        }
    }

    private static TestDevice NewCrane() => new("AA:BB:CC:DD:EE:FF", 2, "Crane", DeviceType.MK6);

    [Fact]
    public void Snapshot_PublishesAppAndEveryDevice_RetainedQos1()
    {
        var rig = new Rig(devices: NewCrane());

        var messages = rig.Snapshot();

        messages.Select(m => m.Topic).Should().Equal(App, Crane);
        messages.Should().OnlyContain(m => m.Retain && m.QosLevel == 1 && m.Payload.StartsWith("{"));
    }

    [Fact]
    public void Disabled_PublishesNothing_SubscribesToNothing_AndClearsEarlierConfigs()
    {
        var rig = new Rig(devices: NewCrane());
        rig.Snapshot();
        rig.Publisher.Stop();

        rig.Settings.Enabled = false;
        var messages = rig.Restart();

        messages.Select(m => (m.Topic, m.Payload)).Should().BeEquivalentTo([(App, string.Empty), (Crane, string.Empty)]);
        rig.Publisher.Subscriptions.Should().BeEmpty();
        rig.Publisher.Stop();
        rig.Restart().Should().BeEmpty("the stored set is empty now");
    }

    [Fact]
    public void Enabled_SubscribesToTheHaBirthTopic()
    {
        var rig = new Rig();
        rig.Publisher.Start();

        rig.Publisher.Subscriptions.Should().Equal(new MqttSubscription("homeassistant/status", 1));
        rig.Publisher.Name.Should().Be("discovery");
        rig.Publisher.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void DeviceAdded_IsPublished_RenameRepublishes_RemovalClears()
    {
        var rig = new Rig();
        rig.Snapshot();
        var device = NewCrane();

        rig.Clients.Devices.Add(device);
        rig.Take().Select(m => m.Topic).Should().Equal(Crane);

        device.Set("Name", "Big Crane");
        var rename = rig.Take().Should().ContainSingle().Subject;
        rename.Topic.Should().Be(Crane);
        rename.Payload.Should().Contain("Big Crane");

        device.Set("BatteryVoltage", "7.4");
        rig.Take().Should().BeEmpty("the battery is not part of the config");

        rig.Clients.Devices.Remove(device);
        var removed = rig.Take().Should().ContainSingle().Subject;
        (removed.Topic, removed.Payload, removed.Retain).Should().Be((Crane, string.Empty, true));
    }

    [Fact]
    public void VanishedDevice_IsClearedAtTheNextSnapshot()
    {
        var rig = new Rig(devices: NewCrane());
        rig.Snapshot();
        rig.Publisher.Stop();
        rig.Clients.Devices.Clear();

        var messages = rig.Restart();

        messages.Single(m => m.Topic == Crane).Payload.Should().BeEmpty();
        messages.Single(m => m.Topic == App).Payload.Should().NotBeEmpty();
    }

    [Fact]
    public void ChangedDiscoveryPrefix_ClearsTheOldNodes_AndPublishesTheNewOnes()
    {
        var rig = new Rig(devices: NewCrane());
        rig.Snapshot();
        rig.Publisher.Stop();

        rig.Settings.Prefix = "ha2";
        var messages = rig.Restart();

        messages.Where(m => m.Payload.Length == 0).Select(m => m.Topic).Should().BeEquivalentTo([App, Crane]);
        messages.Where(m => m.Payload.Length > 0).Select(m => m.Topic).Should().BeEquivalentTo(
            ["ha2/device/bc2_abcd1234/config", "ha2/device/bc2_abcd1234_mk6_aabbccddeeff/config"]);
        rig.Publisher.Subscriptions.Should().Equal(new MqttSubscription("ha2/status", 1));
    }

    [Fact]
    public void ChangedComponentSet_ClearsTheNodeBeforeItIsPublishedAgain()
    {
        var rig = new Rig(devices: NewCrane());
        rig.Snapshot();
        rig.Publisher.Stop();

        rig.Control.AllowControl = false;
        var messages = rig.Restart();

        // only the app node changes its components (the device has no control entities); the signature covers both
        messages.Select(m => (m.Topic, Empty: m.Payload.Length == 0)).Should().Equal(
            (App, true), (Crane, true), (App, false), (Crane, false));
        JsonDocument.Parse(messages[2].Payload).RootElement.GetProperty("cmps").EnumerateObject().Select(p => p.Name)
            .Should().NotContain("stop_all");
    }

    [Fact]
    public void ChangedTopicPrefix_RepublishesTheSameUniqueIdsWithoutClearing()
    {
        var rig = new Rig(devices: NewCrane());
        rig.Snapshot();
        rig.Publisher.Stop();

        rig.Clients.Topics.SetPrefix("bc2/other");
        var messages = rig.Restart();

        messages.Should().OnlyContain(m => m.Payload.Contains("bc2/other/"));
        messages.Should().HaveCount(2);
    }

    [Fact]
    public void Snapshot_RepublishesEverything_EvenWhenNothingChanged()
    {
        var rig = new Rig(devices: NewCrane());
        rig.Snapshot();

        rig.Publisher.PublishSnapshot();

        rig.Take().Should().HaveCount(2);
    }

    [Fact]
    public void BirthMessage_RequestsASnapshot_RateLimited_RetainedAndOfflineIgnored()
    {
        var rig = new Rig();
        rig.Publisher.Start();
        var session = new CountingSession();

        rig.Publisher.OnMessage(new MqttReceived("homeassistant/status", "online", true), session);
        rig.Publisher.OnMessage(new MqttReceived("homeassistant/status", "offline", false), session);
        rig.Publisher.OnMessage(new MqttReceived("other/status", "online", false), session);
        session.Snapshots.Should().Be(0);

        rig.Publisher.OnMessage(new MqttReceived("homeassistant/status", "online", false), session);
        rig.Publisher.OnMessage(new MqttReceived("homeassistant/status", "online", false), session);
        session.Snapshots.Should().Be(1);

        rig.Clients.Clock.Advance(TimeSpan.FromSeconds(3));
        rig.Publisher.OnMessage(new MqttReceived("homeassistant/status", "online", false), session);
        session.Snapshots.Should().Be(2);
    }

    [Fact]
    public void WithoutValuesSettings_NoChannelsAndNoButtons()
    {
        var rig = new Rig(values: false, control: false, devices: NewCrane());

        var messages = rig.Snapshot();

        messages.Should().OnlyContain(m => !m.Payload.Contains("\"ch0\"") && !m.Payload.Contains("stop_all"));
    }

    [Fact]
    public void AfterStop_NothingIsPublishedAnyMore()
    {
        var rig = new Rig(devices: NewCrane());
        rig.Snapshot();
        rig.Publisher.Stop();

        rig.Publisher.PublishSnapshot();
        rig.Clients.Devices.Add(new TestDevice("11:22:33:44:55:66"));

        rig.Take().Should().BeEmpty();
    }

    [Fact]
    public void InfoPayload_AnnouncesTheDiscoveryFlag()
    {
        var json = MqttPayloads.AppInfo("1", "windows", "id", DateTimeOffset.UnixEpoch, true, new Dictionary<string, bool> { ["discovery"] = true });

        JsonDocument.Parse(json).RootElement.GetProperty("features").GetProperty("discovery").GetBoolean().Should().BeTrue();
    }
}
