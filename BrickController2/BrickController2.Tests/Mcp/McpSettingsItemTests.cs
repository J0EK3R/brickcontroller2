using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

public class McpSettingsItemTests
{
    private readonly Mock<IMcpServerService> _server = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<ITranslationService> _translation = new();
    private readonly List<string> _clipboard = [];

    public McpSettingsItemTests()
    {
        _translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(k => k);
        _server.SetupGet(s => s.Port).Returns(8765);
        _server.SetupGet(s => s.Token).Returns("abcdefgh-token");
        _server.SetupGet(s => s.TraceCapacity).Returns(2000);
        _server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Stopped, null, null));
        _server.Setup(s => s.SetEnabledAsync(It.IsAny<bool>())).Returns(Task.CompletedTask);
        _server.Setup(s => s.SetPortAsync(It.IsAny<int>())).Returns(Task.CompletedTask);
        _server.SetupGet(s => s.IsEnabled).Returns(true);
        _server.Setup(s => s.BuildClaudeCommand()).Returns("claude mcp add ...");
    }

    private CultureInfo _culture = CultureInfo.InvariantCulture;
    private McpTexts Texts => new(() => _culture);

    private static void Inline(Action action) => action();

    private McpEnabledSettingsItem Enabled() => new(_server.Object, Texts, Inline);
    private McpPortSettingsItem Port() => new(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private McpTokenSettingsItem Token() => new(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline, text => { _clipboard.Add(text); return Task.CompletedTask; });
    private McpBufferSettingsItem Buffer() => new(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);

    [Fact]
    public void AllRows_ShareTheMcpGroupAndComeAfterBuiltInAndUsbRows()
    {
        ISettingsItem[] rows = [Enabled(), Port(), Token(), Buffer()];

        rows.Select(r => r.GroupId).Should().OnlyContain(g => g == "MCP");
        rows.Select(r => r.Order).Should().Equal(200, 210, 220, 230);
        rows.Select(r => r.TitleKey).Should().Equal("MCP server", "MCP port", "MCP token", "MCP trace buffer");
        rows.All(r => r.IsVisible).Should().BeTrue();
    }

    [Fact]
    public void EnabledRow_IsAToggleThatReflectsAndChangesTheServerState()
    {
        _server.SetupGet(s => s.IsEnabled).Returns(false);
        var row = Enabled();

        row.IsToggled.Should().BeFalse();
        row.IsToggled = true;

        _server.Verify(s => s.SetEnabledAsync(true), Times.Once);
        (row is ISettingsToggleItem).Should().BeTrue();
    }

    [Fact]
    public void EnabledRow_SettingTheCurrentValue_DoesNothing()
    {
        _server.SetupGet(s => s.IsEnabled).Returns(true);

        Enabled().IsToggled = true;

        _server.Verify(s => s.SetEnabledAsync(It.IsAny<bool>()), Times.Never);
    }

    [Theory]
    [InlineData(McpServerState.Stopped, null, null, "")]
    [InlineData(McpServerState.Starting, null, null, "Starting...")]
    [InlineData(McpServerState.Running, "http://1.2.3.4:8765/mcp", null, "http://1.2.3.4:8765/mcp")]
    [InlineData(McpServerState.Error, null, "port in use", "Error: port in use")]
    public void PortRow_ShowsPortAndStatusLine(McpServerState state, string? url, string? error, string expected)
    {
        _server.SetupGet(s => s.Status).Returns(new McpServerStatus(state, url, error));
        var row = Port();

        row.Value.Should().Be("8765");
        row.Status.Should().Be(expected);
    }

    [Fact]
    public async Task PortRow_ValidInput_SetsThePort()
    {
        _dialogs.Setup(d => d.ShowInputDialogAsync("8765", "MCP port", "Ok", "Cancel", KeyboardType.Numeric, It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InputDialogResult(true, "9000"));

        await Port().OnPressedAsync();

        _server.Verify(s => s.SetPortAsync(9000), Times.Once);
    }

    [Fact]
    public async Task PortRow_CancelledOrOutOfRange_ChangesNothing()
    {
        _dialogs.SetupSequence(d => d.ShowInputDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<KeyboardType>(), It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InputDialogResult(false, "9000"))
            .ReturnsAsync(new InputDialogResult(true, "80"))
            .ReturnsAsync(new InputDialogResult(true, "8765"));
        var row = Port();

        await row.OnPressedAsync();
        await row.OnPressedAsync();
        await row.OnPressedAsync();

        _server.Verify(s => s.SetPortAsync(It.IsAny<int>()), Times.Never);
    }

    [Theory]
    [InlineData("1024", true)]
    [InlineData("65535", true)]
    [InlineData("8765", true)]
    [InlineData("1023", false)]
    [InlineData("65536", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    public async Task PortRow_DialogPredicate_ValidatesRange(string text, bool valid)
    {
        Predicate<string>? predicate = null;
        _dialogs.Setup(d => d.ShowInputDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<KeyboardType>(), It.IsAny<Predicate<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, KeyboardType, Predicate<string>, CancellationToken>((_, _, _, _, _, p, _) => predicate = p)
            .ReturnsAsync(new InputDialogResult(false, string.Empty));

        await Port().OnPressedAsync();

        predicate!(text).Should().Be(valid);
    }

    [Fact]
    public async Task TokenRow_NeverShowsTheCompleteToken_AndNothingWhileServerIsOff()
    {
        var row = Token();

        _server.SetupGet(s => s.IsEnabled).Returns(false);
        await row.RefreshPrefixAsync();
        row.Value.Should().Be("-");

        _server.SetupGet(s => s.IsEnabled).Returns(true);
        await row.RefreshPrefixAsync();
        row.Value.Should().Be("abcd...").And.NotContain("token");
    }

    [Fact]
    public void TokenRow_ValueGetter_DoesNotTouchTheToken()
    {
        var row = Token();

        _ = row.Value;

        _server.VerifyGet(s => s.Token, Times.Never);
    }

    [Theory]
    [InlineData(McpTokenSettingsItem.CopyToken, "abcdefgh-token")]
    [InlineData(McpTokenSettingsItem.CopyCommand, "claude mcp add ...")]
    public async Task TokenRow_Copy_PutsTextOnClipboard(string choice, string expected)
    {
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SelectionDialogResult<string>(true, choice));

        await Token().OnPressedAsync();

        _clipboard.Should().Equal(expected);
        _server.Verify(s => s.RegenerateToken(), Times.Never);
    }

    [Fact]
    public async Task TokenRow_Regenerate_CreatesNewToken_AndRaisesValueChanged()
    {
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SelectionDialogResult<string>(true, McpTokenSettingsItem.Regenerate));
        var row = Token();
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await row.OnPressedAsync();

        _server.Verify(s => s.RegenerateToken(), Times.Once);
        raised.Should().Contain("Value");
        row.Value.Should().NotBe("-"); // prefix refreshed
        _clipboard.Should().BeEmpty();
    }

    [Fact]
    public async Task TokenRow_Cancel_DoesNothing()
    {
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SelectionDialogResult<string>(false, string.Empty));

        await Token().OnPressedAsync();

        _clipboard.Should().BeEmpty();
        _server.Verify(s => s.RegenerateToken(), Times.Never);
    }

    [Fact]
    public async Task BufferRow_AppliesSelectedCapacity()
    {
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SelectionDialogResult<string>(true, "10000"));
        var row = Buffer();

        row.Value.Should().Be("2000");
        await row.OnPressedAsync();

        _server.Verify(s => s.SetTraceCapacity(10000), Times.Once);
    }

    [Fact]
    public void Rows_RaiseChangeOnServerStatusChange_AfterAttach_AndStopAfterDetach()
    {
        var row = Port();
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.Attach();
        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        raised.Should().Contain(["Value", "Status"]);

        raised.Clear();
        row.Detach();
        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        raised.Should().BeEmpty();
    }

    [Fact]
    public void GermanCulture_TranslatesTitlesStatusAndSharedGroup()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        _server.SetupGet(s => s.Status).Returns(new McpServerStatus(McpServerState.Starting, null, null));
        ISettingsItem[] rows = [Enabled(), Port(), Token(), Buffer()];

        rows.Select(r => r.TitleKey).Should().Equal("MCP-Server", "MCP-Port", "MCP-Token", "MCP-Trace-Puffer");
        rows.Select(r => r.GroupId).Distinct().Should().Equal("MCP");
        Port().Status.Should().Be("Startet...");
    }

    [Fact]
    public async Task GermanCulture_TokenPickerShowsTranslatedEntries_AndMapsSelectionBack()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        IEnumerable<string>? shown = null;
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<string>, string, string, CancellationToken>((items, _, _, _) => shown = items)
            .ReturnsAsync(new SelectionDialogResult<string>(true, "Token neu erzeugen"));

        await Token().OnPressedAsync();

        shown.Should().Equal("Token kopieren", "Claude-Befehl kopieren", "Token neu erzeugen");
        _server.Verify(s => s.RegenerateToken(), Times.Once);
    }
}
