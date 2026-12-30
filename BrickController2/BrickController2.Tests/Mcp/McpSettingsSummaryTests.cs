// Tests of the clearer MCP settings: dependent rows hide while the server is off, the advanced rows, and the group summary.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.McpServer.Settings;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpSettingsSummaryTests
{
    private readonly Mock<IMcpServerService> _server = new();
    private readonly Mock<IMcpControlSettings> _control = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<ITranslationService> _translation = new();
    private CultureInfo _culture = CultureInfo.InvariantCulture;
    private bool _enabled = true;

    public McpSettingsSummaryTests()
    {
        _server.SetupGet(s => s.IsEnabled).Returns(() => _enabled);
        _server.SetupGet(s => s.Port).Returns(8765);
        _server.SetupGet(s => s.Token).Returns("abcdefgh-token");
        _server.SetupGet(s => s.TraceCapacity).Returns(2000);
        _server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Running, "http://1.2.3.4:8765/mcp", null));
        _translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(k => k);
    }

    private McpTexts Texts => new(() => _culture);

    private static void Inline(Action action) => action();

    private McpGroupSummary Summary(bool withControl = true)
        => new(_server.Object, Texts, Inline, withControl ? _control.Object : null);

    [Fact]
    public void DependentRows_AreHiddenWhileTheServerIsOff_AndTheSwitchStaysVisible()
    {
        _enabled = false;
        ISettingsItem enabled = new McpEnabledSettingsItem(_server.Object, Texts, Inline);
        ISettingsItem port = new McpPortSettingsItem(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);
        ISettingsItem token = new McpTokenSettingsItem(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline, _ => Task.CompletedTask, Mock.Of<BrickController2.McpServer.Access.IMcpQrPresenter>());
        ISettingsItem buffer = new McpBufferSettingsItem(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);

        enabled.IsVisible.Should().BeTrue();
        new[] { port, token, buffer }.Should().OnlyContain(r => !r.IsVisible);

        _enabled = true;

        new[] { port, token, buffer }.Should().OnlyContain(r => r.IsVisible);
    }

    [Fact]
    public void RowsRaiseIsVisible_WhenTheServerStatusChanges()
    {
        var port = new McpPortSettingsItem(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);
        var raised = new List<string?>();
        port.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        port.Attach();
        raised.Clear();

        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);

        raised.Should().Contain(nameof(ISettingsItem.IsVisible));
        port.Detach();
    }

    [Fact]
    public void OnlyTheTraceBufferIsAdvancedAmongTheServerRows()
    {
        ISettingsItem buffer = new McpBufferSettingsItem(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);
        ISettingsItem port = new McpPortSettingsItem(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);

        buffer.IsAdvanced.Should().BeTrue();
        port.IsAdvanced.Should().BeFalse();
    }

    [Fact]
    public void Summary_IsOff_WhenTheServerIsOff()
    {
        _enabled = false;

        var summary = Summary();

        summary.GroupId.Should().Be("MCP");
        summary.Summary.Should().Be("off");
    }

    [Theory]
    [InlineData(false, false, "on \u00B7 :8765")]
    [InlineData(true, false, "on \u00B7 :8765 \u00B7 control allowed \u26A0")]
    [InlineData(true, true, "on \u00B7 :8765 \u00B7 raw send allowed \u26A0")]
    public void Summary_ShowsPortAndTheStrongestPermission(bool allowControl, bool allowRaw, string expected)
    {
        _control.SetupGet(c => c.AllowControl).Returns(allowControl);
        _control.SetupGet(c => c.AllowRaw).Returns(allowRaw);
        _control.SetupGet(c => c.EffectiveRaw).Returns(allowControl && allowRaw);

        Summary().Summary.Should().Be(expected);
    }

    [Fact]
    public void Summary_WithoutControlSwitches_ShowsOnlyServerAndPort()
    {
        Summary(withControl: false).Summary.Should().Be("on \u00B7 :8765");
    }

    [Fact]
    public void Summary_MentionsAnError()
    {
        _server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Error, null, "port in use"));

        Summary(withControl: false).Summary.Should().Be("on \u00B7 :8765 \u00B7 error");
    }

    [Fact]
    public void Summary_IsGerman_InGermanCulture()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        _control.SetupGet(c => c.AllowControl).Returns(true);

        Summary().Summary.Should().Be("an \u00B7 :8765 \u00B7 Steuerung erlaubt \u26A0");
    }

    [Fact]
    public void Summary_RaisesPropertyChanged_ForServerAndControlChanges_UntilDetached()
    {
        var summary = Summary();
        var raised = 0;
        summary.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(ISettingsGroupSummary.Summary) ? 1 : 0;
        summary.Attach();

        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        _control.Raise(c => c.Changed += null, EventArgs.Empty);
        summary.Detach();
        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);

        raised.Should().Be(2);
    }
}
