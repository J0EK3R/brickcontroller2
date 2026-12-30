// Tests of the clearer MQTT settings: dependent rows hide while MQTT is off, the advanced rows and the group summary.
using System;
using System.Collections.Generic;
using System.Globalization;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.Mqtt.Settings;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public class MqttSettingsSummaryTests
{
    private readonly Mock<IMqttClientService> _client = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<ITranslationService> _translation = new();
    private readonly MemoryPreferences _preferences = new();
    private readonly MqttSettings _settings;
    private readonly MqttDiscoverySettings _discovery;
    private readonly MqttControlSettings _control;
    private CultureInfo _culture = CultureInfo.InvariantCulture;
    private bool _enabled = true;
    private MqttStatus _status = new(MqttState.Stopped);

    public MqttSettingsSummaryTests()
    {
        _settings = new MqttSettings(_preferences, new FakeMqttEnvironment());
        _discovery = new MqttDiscoverySettings(_preferences);
        _control = new MqttControlSettings(_preferences);
        _client.SetupGet(c => c.IsEnabled).Returns(() => _enabled);
        _client.SetupGet(c => c.Status).Returns(() => _status);
        _translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(k => k);
    }

    private MqttTexts Texts => new(() => _culture);

    private static void Inline(Action action) => action();

    private MqttBrokerSettingsItem Broker() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttClientIdSettingsItem ClientId() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttLogLevelSettingsItem LogLevel() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttDiscoveryPrefixSettingsItem DiscoveryPrefix() => new(_discovery, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttMaxHoldSettingsItem MaxHold() => new(_control, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);

    private MqttGroupSummary Summary(bool withControl = true)
        => new(_client.Object, _settings, Texts, Inline, withControl ? _control : null);

    [Fact]
    public void DependentRows_AreHiddenWhileMqttIsOff_AndTheSwitchStaysVisible()
    {
        _enabled = false;
        ISettingsItem enabled = new MqttEnabledSettingsItem(_client.Object, Texts, Inline);

        enabled.IsVisible.Should().BeTrue();
        ((ISettingsItem)Broker()).IsVisible.Should().BeFalse();
        ((ISettingsItem)ClientId()).IsVisible.Should().BeFalse();

        _enabled = true;

        ((ISettingsItem)Broker()).IsVisible.Should().BeTrue();
        ((ISettingsItem)ClientId()).IsVisible.Should().BeTrue();
    }

    [Fact]
    public void ClientIdLogLevelDiscoveryPrefixAndMaxHold_AreAdvanced_TheOthersAreNot()
    {
        ((ISettingsItem)ClientId()).IsAdvanced.Should().BeTrue();
        ((ISettingsItem)LogLevel()).IsAdvanced.Should().BeTrue();
        ((ISettingsItem)DiscoveryPrefix()).IsAdvanced.Should().BeTrue();
        ((ISettingsItem)MaxHold()).IsAdvanced.Should().BeTrue();
        ((ISettingsItem)Broker()).IsAdvanced.Should().BeFalse();
    }

    [Fact]
    public void DiscoveryPrefix_NeedsMqttAndTheDiscoverySwitch()
    {
        ISettingsItem row = DiscoveryPrefix();
        _discovery.Enabled = false;

        row.IsVisible.Should().BeFalse();

        _discovery.Enabled = true;
        row.IsVisible.Should().BeTrue();

        _enabled = false;
        row.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void MaxHold_NeedsMqttAndAllowControl()
    {
        ISettingsItem row = MaxHold();
        _control.AllowControl = false;

        row.IsVisible.Should().BeFalse();

        _control.AllowControl = true;
        row.IsVisible.Should().BeTrue();

        _enabled = false;
        row.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void RowsRaiseIsVisible_WhenTheClientStatusChanges()
    {
        var row = Broker();
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        row.Attach();
        raised.Clear();

        _client.Raise(c => c.StatusChanged += null, EventArgs.Empty);

        raised.Should().Contain(nameof(ISettingsItem.IsVisible));
        row.Detach();
    }

    [Fact]
    public void Summary_IsOff_WhenMqttIsOff()
    {
        _enabled = false;

        var summary = Summary();

        summary.GroupId.Should().Be("MQTT");
        summary.Summary.Should().Be("off");
    }

    [Fact]
    public void Summary_ShowsTheBrokerStateAndTheControlWarning()
    {
        _settings.Broker = "mosquitto.fritz.box:1883";
        var summary = Summary();

        summary.Summary.Should().Be("on \u00B7 mosquitto.fritz.box:1883");

        _status = new MqttStatus(MqttState.Connected);
        summary.Summary.Should().Be("on \u00B7 mosquitto.fritz.box:1883 \u00B7 connected");

        _control.AllowControl = true;
        summary.Summary.Should().Be("on \u00B7 mosquitto.fritz.box:1883 \u00B7 connected \u00B7 control allowed \u26A0");

        _status = new MqttStatus(MqttState.Error, "refused");
        summary.Summary.Should().Be("on \u00B7 mosquitto.fritz.box:1883 \u00B7 error \u00B7 control allowed \u26A0");
    }

    [Fact]
    public void Summary_WithoutBrokerAndControlSwitch_ShowsADash()
    {
        Summary(withControl: false).Summary.Should().Be("on \u00B7 -");
    }

    [Fact]
    public void Summary_IsGerman_InGermanCulture()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        _settings.Broker = "broker";
        _status = new MqttStatus(MqttState.Connected);

        Summary().Summary.Should().Be("an \u00B7 broker \u00B7 verbunden");
    }

    [Fact]
    public void Summary_RaisesPropertyChanged_ForClientChanges_UntilDetached()
    {
        var summary = Summary();
        var raised = 0;
        summary.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(ISettingsGroupSummary.Summary) ? 1 : 0;
        summary.Attach();

        _client.Raise(c => c.StatusChanged += null, EventArgs.Empty);
        summary.Detach();
        _client.Raise(c => c.StatusChanged += null, EventArgs.Empty);

        raised.Should().Be(1);
    }
}
