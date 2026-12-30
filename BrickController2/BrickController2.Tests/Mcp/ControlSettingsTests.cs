using System;
using System.Collections.Generic;
using System.Globalization;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Preferences;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The two switches: defaults, persistence rules and the confirmation dialogs of the settings rows.
/// </summary>
public class ControlSettingsTests
{
    private readonly Mock<IPreferencesService> _preferences = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<IMcpServerService> _server = new();
    private readonly Mock<ITranslationService> _translation = new();
    private CultureInfo _culture = CultureInfo.InvariantCulture;
    private McpTexts Texts => new(() => _culture);
    private bool _stored;
    private bool _storedRaw;

    public ControlSettingsTests()
    {
        _preferences.Setup(p => p.Get("AllowControl", false, "Mcp")).Returns(() => _stored);
        _preferences.Setup(p => p.Set("AllowControl", It.IsAny<bool>(), "Mcp")).Callback<string, bool, string?>((_, v, _) => _stored = v);
        _preferences.Setup(p => p.Get("AllowRaw", false, "Mcp")).Returns(() => _storedRaw);
        _preferences.Setup(p => p.Set("AllowRaw", It.IsAny<bool>(), "Mcp")).Callback<string, bool, string?>((_, v, _) => _storedRaw = v);
        _translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(k => k);
        // the rows are only shown while the server is on
        _server.SetupGet(s => s.IsEnabled).Returns(true);
    }

    private McpControlSettings Settings() => new(_preferences.Object);

    private void Answer(bool answer)
        => _dialogs.Setup(d => d.ShowQuestionDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult(answer));

    [Fact]
    public void Both_SwitchesAreOffByDefault()
    {
        var settings = Settings();

        settings.AllowControl.Should().BeFalse();
        settings.AllowRaw.Should().BeFalse();
        settings.EffectiveRaw.Should().BeFalse();
    }

    [Fact]
    public void BothSwitches_ArePersistedAndRestoredByANewInstance()
    {
        var settings = Settings();

        settings.AllowControl = true;
        settings.AllowRaw = true;

        _preferences.Verify(p => p.Set("AllowControl", true, "Mcp"), Times.Once);
        _preferences.Verify(p => p.Set("AllowRaw", true, "Mcp"), Times.Once);
        settings.EffectiveRaw.Should().BeTrue();
        var restored = Settings();
        restored.AllowControl.Should().BeTrue("a new instance (app restart) reads the persisted value");
        restored.AllowRaw.Should().BeTrue("raw is persisted as well");
    }

    [Fact]
    public void Loading_RaisesNoChangedEventAndWritesNothing()
    {
        _stored = true;
        _storedRaw = true;
        var count = 0;

        var settings = Settings();
        settings.Changed += (_, _) => count++;
        _ = (settings.AllowControl, settings.AllowRaw);

        count.Should().Be(0);
        _preferences.Verify(p => p.Set(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void SwitchingControlOff_ClearsRawPersistently()
    {
        var settings = Settings();
        settings.AllowControl = true;
        settings.AllowRaw = true;

        settings.AllowControl = false;
        settings.AllowControl = true;

        _preferences.Verify(p => p.Set("AllowRaw", false, "Mcp"), Times.Once);
        Settings().AllowRaw.Should().BeFalse("raw must not come back silently when control is switched on again");
    }

    [Fact]
    public void SwitchingControlOff_ClearsRawBeforeWritingControl()
    {
        var settings = Settings();
        settings.AllowControl = true;
        settings.AllowRaw = true;
        var writes = new List<string>();
        _preferences.Setup(p => p.Set("AllowRaw", false, "Mcp")).Callback<string, bool, string?>((_, v, _) => { _storedRaw = v; writes.Add("raw"); });
        _preferences.Setup(p => p.Set("AllowControl", false, "Mcp")).Callback<string, bool, string?>((_, v, _) => { _stored = v; writes.Add("control"); });

        settings.AllowControl = false;

        writes.Should().Equal("raw", "control");
    }

    [Fact]
    public void RawSwitchedOnWhileControlIsOff_StaysOnWhenControlIsSwitchedOn()
    {
        var settings = Settings();

        settings.AllowRaw = true;
        settings.EffectiveRaw.Should().BeFalse("raw needs control");
        settings.AllowControl = true;

        settings.AllowRaw.Should().BeTrue("a confirmed choice of the user is neither refused nor cleared");
        settings.EffectiveRaw.Should().BeTrue();
    }

    [Fact]
    public void SwitchingControlOff_DoesNotWriteRawWhenItWasAlreadyOff()
    {
        var settings = Settings();
        settings.AllowControl = true;

        settings.AllowControl = false;

        _preferences.Verify(p => p.Set("AllowRaw", It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void RawIsOnlyEffectiveWithControl_AndControlOffSwitchesRawOffToo()
    {
        var settings = Settings();
        settings.AllowControl = true;
        settings.AllowRaw = true;

        settings.AllowControl = false;

        settings.AllowRaw.Should().BeFalse();
        settings.EffectiveRaw.Should().BeFalse();
    }

    [Fact]
    public void Changed_IsRaisedOnlyForRealChanges()
    {
        var settings = Settings();
        var count = 0;
        settings.Changed += (_, _) => count++;

        settings.AllowControl = false;
        settings.AllowControl = true;
        settings.AllowControl = true;
        settings.AllowRaw = true;
        settings.AllowRaw = true;

        count.Should().Be(2);
    }

    [Fact]
    public void Rows_ShareTheMcpGroupAndHaveOrders240And250()
    {
        var settings = Settings();
        ISettingsItem[] rows =
        [
            new McpAllowControlSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a()),
            new McpAllowRawSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a()),
        ];

        rows.Select(r => r.GroupId).Should().OnlyContain(g => g == "MCP");
        rows.Select(r => r.Order).Should().Equal(240, 250);
        rows.Select(r => r.TitleKey).Should().Equal("MCP allow control", "MCP allow raw send ⚠");
        rows.Should().AllBeAssignableTo<ISettingsToggleItem>();
    }

    [Fact]
    public async Task EnablingAsksForConfirmationAndOnlyYesTurnsTheSwitchOn()
    {
        var settings = Settings();
        var row = new McpAllowControlSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        Answer(false);

        await row.SetToggledAsync(true);
        settings.AllowControl.Should().BeFalse();

        Answer(true);
        await row.SetToggledAsync(true);

        settings.AllowControl.Should().BeTrue();
        row.IsToggled.Should().BeTrue();
        _dialogs.Verify(d => d.ShowQuestionDialogAsync(It.IsAny<string>(), It.Is<string>(m => m.Contains("Anyone with the token")), "Yes", "No", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task DecliningMakesTheSwitchSnapBack()
    {
        var row = new McpAllowRawSettingsItem(Settings(), _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Answer(false);

        await row.SetToggledAsync(true);

        raised.Should().Contain(nameof(ISettingsToggleItem.IsToggled));
        row.IsToggled.Should().BeFalse();
    }

    [Fact]
    public async Task ACancelledDialogCountsAsNo()
    {
        var settings = Settings();
        var row = new McpAllowControlSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        _dialogs.Setup(d => d.ShowQuestionDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await row.SetToggledAsync(true);

        settings.AllowControl.Should().BeFalse();
    }

    [Fact]
    public async Task SwitchingOffNeedsNoConfirmationAndTakesEffectAtOnce()
    {
        var settings = Settings();
        settings.AllowControl = true;
        var row = new McpAllowControlSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());

        await row.SetToggledAsync(false);

        settings.AllowControl.Should().BeFalse();
        _dialogs.Verify(d => d.ShowQuestionDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void TheRawRowFollowsTheSwitchWhenControlIsTurnedOffElsewhere()
    {
        var settings = Settings();
        settings.AllowControl = true;
        settings.AllowRaw = true;
        var row = new McpAllowRawSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        var raised = 0;
        row.PropertyChanged += (_, _) => raised++;
        row.Attach();
        raised = 0;

        settings.AllowControl = false;

        raised.Should().BeGreaterThan(0);
        row.IsToggled.Should().BeFalse();
        row.Detach();
    }

    [Fact]
    public async Task GermanCulture_TranslatesTitlesAndTheConfirmationDialog()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        var raw = new McpAllowRawSettingsItem(Settings(), _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        var control = new McpAllowControlSettingsItem(Settings(), _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        Answer(false);

        await raw.SetToggledAsync(true);

        raw.TitleKey.Should().Be("MCP Rohdaten senden erlauben ⚠");
        control.TitleKey.Should().Be("MCP Steuerung erlauben");
        raw.GroupId.Should().Be(control.GroupId);
        _dialogs.Verify(d => d.ShowQuestionDialogAsync("MCP Rohdaten senden erlauben ⚠", It.Is<string>(m => m.StartsWith("Sendet freie Telegramme")), "Yes", "No", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Rows_AreHiddenWhileTheServerIsOff()
    {
        var settings = Settings();
        settings.AllowControl = true;
        _server.SetupGet(s => s.IsEnabled).Returns(false);
        ISettingsItem[] rows =
        [
            new McpAllowControlSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a()),
            new McpAllowRawSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a()),
        ];

        rows.Should().OnlyContain(r => !r.IsVisible);
    }

    [Fact]
    public void RawRow_IsAdvancedAndNeedsControl_ControlRowIsBasic()
    {
        var settings = Settings();
        var control = new McpAllowControlSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        var raw = new McpAllowRawSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());

        ((ISettingsItem)control).IsAdvanced.Should().BeFalse();
        ((ISettingsItem)raw).IsAdvanced.Should().BeTrue();
        control.IsVisible.Should().BeTrue();
        raw.IsVisible.Should().BeFalse("raw send needs control");

        settings.AllowControl = true;

        raw.IsVisible.Should().BeTrue();
    }

    [Fact]
    public void RawRow_RaisesIsVisible_WhenControlOrServerChange()
    {
        var settings = Settings();
        var raw = new McpAllowRawSettingsItem(settings, _server.Object, _dialogs.Object, _translation.Object, Texts, a => a());
        var raised = new List<string?>();
        raw.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        raw.Attach();
        raised.Clear();

        settings.AllowControl = true;
        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);

        raised.Count(n => n == nameof(ISettingsItem.IsVisible)).Should().Be(2);
        raw.Detach();
    }
}
