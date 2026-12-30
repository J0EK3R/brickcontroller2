using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

/// <summary>
/// The eight rows: group, order, values and what pressing them does (mocked dialogs, mocked client service).
/// </summary>
public class MqttSettingsItemTests
{
    private readonly Mock<IMqttClientService> _client = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<ITranslationService> _translation = new();
    private readonly MqttSettings _settings = new(new MemoryPreferences(), new FakeMqttEnvironment());
    private readonly MemorySecretStore _secrets = new();

    public MqttSettingsItemTests()
    {
        _translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(k => k);
        _client.SetupGet(c => c.Status).Returns(new MqttStatus(MqttState.Stopped));
        _client.SetupGet(c => c.IsEnabled).Returns(false);
        _client.Setup(c => c.RestartAsync()).Returns(Task.CompletedTask);
        _client.Setup(c => c.SetEnabledAsync(It.IsAny<bool>())).Returns(Task.CompletedTask);
    }

    private CultureInfo _culture = CultureInfo.InvariantCulture;
    private MqttTexts Texts => new(() => _culture);

    private static void Inline(Action action) => action();

    private MqttEnabledSettingsItem Enabled() => new(_client.Object, Texts, Inline);
    private MqttBrokerSettingsItem Broker() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttTlsSettingsItem Tls() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttUserSettingsItem User() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttPasswordSettingsItem Password() => new(_secrets, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttPrefixSettingsItem Prefix() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttClientIdSettingsItem ClientId() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private MqttLogLevelSettingsItem LogLevel() => new(_settings, _client.Object, _dialogs.Object, _translation.Object, Texts, Inline);

    // The input dialog answers with the given text (or cancel).
    private void AnswerInput(string? text)
        => _dialogs.Setup(d => d.ShowInputDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<KeyboardType>(), It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InputDialogResult(text is not null, text ?? string.Empty));

    private void AnswerSelection(string? item)
        => _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SelectionDialogResult<string>(item is not null, item ?? string.Empty));

    [Fact]
    public void AllRows_ShareTheMqttGroup_AndComeAfterTheOtherBlocks()
    {
        ISettingsItem[] rows = [Enabled(), Broker(), Tls(), User(), Password(), Prefix(), ClientId(), LogLevel()];

        rows.Select(r => r.GroupId).Should().OnlyContain(g => g == "MQTT");
        rows.Select(r => r.Order).Should().Equal(300, 310, 320, 330, 340, 350, 360, 370);
        rows.Select(r => r.TitleKey).Should().Equal(
            "MQTT", "MQTT broker", "MQTT TLS", "MQTT user", "MQTT password", "MQTT topic prefix", "MQTT client id", "MQTT log level");
    }

    [Fact]
    public void EnabledRow_IsAToggle_ThatSwitchesTheClient()
    {
        var row = Enabled();

        row.IsToggled.Should().BeFalse();
        row.IsToggled = true;

        _client.Verify(c => c.SetEnabledAsync(true), Times.Once);
        (row is ISettingsToggleItem).Should().BeTrue();
    }

    [Fact]
    public void EnabledRow_SettingTheCurrentValue_DoesNothing()
    {
        Enabled().IsToggled = false;

        _client.Verify(c => c.SetEnabledAsync(It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task BrokerRow_ShowsStatusAndStoresAValidAddress_ThenRestarts()
    {
        _client.SetupGet(c => c.Status).Returns(new MqttStatus(MqttState.Connected));
        var row = Broker();
        row.Value.Should().Be("-");
        row.Status.Should().Be("Connected");
        AnswerInput(" broker:1884 ");

        await row.OnPressedAsync();

        _settings.Broker.Should().Be("broker:1884");
        row.Value.Should().Be("broker:1884");
        _client.Verify(c => c.RestartAsync(), Times.Once);
    }

    [Fact]
    public async Task BrokerRow_IgnoresCancelAndInvalidText()
    {
        var row = Broker();

        AnswerInput(null);
        await row.OnPressedAsync();
        AnswerInput("bad host");
        await row.OnPressedAsync();

        _settings.Broker.Should().BeEmpty();
        _client.Verify(c => c.RestartAsync(), Times.Never);
    }

    [Fact]
    public void BrokerRow_ShowsTheErrorStatus()
    {
        _client.SetupGet(c => c.Status).Returns(new MqttStatus(MqttState.Error, "not authorised"));

        Broker().Status.Should().Be("Error: not authorised");
    }

    [Fact]
    public async Task UserRow_StoresTheName()
    {
        AnswerInput("bc2");

        await User().OnPressedAsync();

        _settings.User.Should().Be("bc2");
    }

    [Fact]
    public async Task PasswordRow_GoesToTheSecretStore_NotToThePreferences_AndShowsDots()
    {
        var row = Password();
        row.Value.Should().Be("-");
        AnswerInput("hunter2");

        await row.OnPressedAsync();

        _secrets.Secret.Should().Be("hunter2");
        row.Value.Should().Be("********");
        row.Value.Should().NotContain("hunter2");
        _client.Verify(c => c.RestartAsync(), Times.Once);
    }

    [Fact]
    public async Task PasswordRow_AnEmptyAnswerRemovesThePassword_AndTheDialogNeverShowsTheOldOne()
    {
        _secrets.Secret = "old";
        var row = Password();
        string? shown = null;
        _dialogs.Setup(d => d.ShowInputDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<KeyboardType>(), It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, KeyboardType, Predicate<string>, CancellationToken>((initial, _, _, _, _, _, _) => shown = initial)
            .ReturnsAsync(new InputDialogResult(true, string.Empty));

        await row.OnPressedAsync();

        shown.Should().BeEmpty();
        _secrets.Secret.Should().BeNull();
    }

    [Fact]
    public async Task PasswordRow_AttachReadsTheStoreToShowTheDots()
    {
        _secrets.Secret = "old";
        var row = Password();

        row.Attach();
        await Wait.UntilAsync(() => row.Value == "********", "dots");
        row.Detach();
    }

    [Fact]
    public async Task PrefixRow_ValidatesAndStores_AndEmptyRestoresTheDefault()
    {
        var row = Prefix();
        row.Value.Should().Be("bc2/desktop-4f2a");

        AnswerInput("home/lego");
        await row.OnPressedAsync();
        _settings.TopicPrefix.Should().Be("home/lego");

        AnswerInput("bad/#");
        await row.OnPressedAsync();
        _settings.TopicPrefix.Should().Be("home/lego");

        AnswerInput(string.Empty);
        await row.OnPressedAsync();
        _settings.TopicPrefix.Should().Be("bc2/desktop-4f2a");
    }

    [Fact]
    public async Task ClientIdRow_RejectsAnEmptyId()
    {
        var before = _settings.ClientId;
        AnswerInput(string.Empty);

        await ClientId().OnPressedAsync();
        _settings.ClientId.Should().Be(before);

        AnswerInput("my-client");
        await ClientId().OnPressedAsync();
        _settings.ClientId.Should().Be("my-client");
    }

    [Fact]
    public async Task TlsRow_OffersThreeChoices_AndAppliesTheSelection()
    {
        IEnumerable<string>? offered = null;
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<string>, string, string, CancellationToken>((items, _, _, _) => offered = items.ToArray())
            .ReturnsAsync(new SelectionDialogResult<string>(true, "On (accept any certificate)"));
        var row = Tls();
        row.Value.Should().Be("Off");

        await row.OnPressedAsync();

        offered.Should().Equal("Off", "On", "On (accept any certificate)");
        _settings.Tls.Should().Be(MqttTlsMode.AcceptAnyCertificate);
        row.Value.Should().Be("On (accept any certificate)");
        _client.Verify(c => c.RestartAsync(), Times.Once);
    }

    [Fact]
    public async Task LogLevelRow_OffersTheFiveLevels_DefaultsToWarning()
    {
        var row = LogLevel();
        row.Value.Should().Be("Warning");
        AnswerSelection("Debug");

        await row.OnPressedAsync();

        _settings.LogLevel.Should().Be(MqttLogLevelSetting.Debug);
    }

    [Fact]
    public async Task ChoiceRows_IgnoreCancel()
    {
        AnswerSelection(null);

        await LogLevel().OnPressedAsync();

        _settings.LogLevel.Should().Be(MqttLogLevelSetting.Warning);
        _client.Verify(c => c.RestartAsync(), Times.Never);
    }

    [Fact]
    public void StatusChanges_AreDispatchedAndRaisePropertyChanged()
    {
        var row = Broker();
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.Attach();

        _client.Raise(c => c.StatusChanged += null, EventArgs.Empty);
        row.Detach();
        _client.Raise(c => c.StatusChanged += null, EventArgs.Empty);

        changed.Should().Equal("Value", "Status", "IsVisible");
    }

    [Fact]
    public void GermanCulture_TranslatesTitlesGroupStatusAndChoices()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        _client.SetupGet(c => c.Status).Returns(new MqttStatus(MqttState.Connected));
        ISettingsItem[] rows = [Enabled(), Broker(), Tls(), User(), Password(), Prefix(), ClientId(), LogLevel()];

        rows.Select(r => r.TitleKey).Should().Equal(
            "MQTT", "MQTT-Broker", "MQTT-TLS", "MQTT-Benutzer", "MQTT-Passwort", "MQTT-Topic-Präfix", "MQTT-Client-ID", "MQTT-Log-Level");
        rows.Select(r => r.GroupId).Distinct().Should().Equal("MQTT");
        Broker().Status.Should().Be("Verbunden");
        Tls().Value.Should().Be("Aus");
    }

    [Fact]
    public async Task GermanCulture_ChoiceDialogOffersTranslatedValues_AndMapsByIndex()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        IEnumerable<string>? offered = null;
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<string>, string, string, CancellationToken>((items, _, _, _) => offered = items)
            .ReturnsAsync(new SelectionDialogResult<string>(true, "Ein"));

        await Tls().OnPressedAsync();

        offered.Should().Equal("Aus", "Ein", "Ein (jedes Zertifikat akzeptieren)");
        _settings.Tls.Should().Be(MqttTlsMode.On);
    }
}
