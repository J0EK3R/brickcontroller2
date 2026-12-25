using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Access;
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
    private readonly FakeQrPresenter _qr = new();
    private const string Payload = "{\"mcpServers\":{\"bc2\":{\"headers\":{\"Authorization\":\"Bearer abcdefgh-token\"}}}}";

    /// <summary>
    /// Remembers what was shown and keeps the code "open" until the test ends it or the token is cancelled.
    /// </summary>
    private sealed class FakeQrPresenter : IMcpQrPresenter
    {
        public List<McpQrContent> Shown { get; } = [];
        public TaskCompletionSource Closed { get; set; } = new();
        public CancellationToken Token { get; private set; }
        public bool Covers { get; set; }
        public Action? OnShown { get; set; }

        bool IMcpQrPresenter.CoversSettingsPage => Covers;

        public async Task ShowAsync(McpQrContent content, CancellationToken token)
        {
            Shown.Add(content);
            Token = token;
            OnShown?.Invoke();
            await using var registration = token.Register(() => Closed.TrySetResult());
            await Closed.Task;
        }
    }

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
        _server.Setup(s => s.GetAccess()).Returns(McpAccess.Available("http://192.168.0.5:8765/mcp", ["http://10.0.0.2:8765/mcp"], Payload));
    }

    private CultureInfo _culture = CultureInfo.InvariantCulture;
    private McpTexts Texts => new(() => _culture);

    private static void Inline(Action action) => action();

    private McpEnabledSettingsItem Enabled() => new(_server.Object, Texts, Inline);
    private McpPortSettingsItem Port() => new(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline);
    private McpTokenSettingsItem Token() => new(_server.Object, _dialogs.Object, _translation.Object, Texts, Inline, text => { _clipboard.Add(text); return Task.CompletedTask; }, _qr);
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

        shown.Should().Equal("Token kopieren", "Claude-Befehl kopieren", "QR-Code anzeigen", "Token neu erzeugen");
        _server.Verify(s => s.RegenerateToken(), Times.Once);
    }

    private void Choose(string entry) =>
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SelectionDialogResult<string>(true, entry));

    [Fact]
    public async Task TokenRow_Picker_OffersShowQrCode()
    {
        IEnumerable<string>? shown = null;
        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<string>, string, string, CancellationToken>((items, _, _, _) => shown = items)
            .ReturnsAsync(new SelectionDialogResult<string>(false, string.Empty));

        await Token().OnPressedAsync();

        shown.Should().Equal("Copy token", "Copy claude command", "Show QR code", "Regenerate token");
    }

    [Fact]
    public async Task ShowQr_ShowsMatrixWarningAndAddress_ButNeverTheToken()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var press = Token().OnPressedAsync();

        SpinWait.SpinUntil(() => _qr.Shown.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        var content = _qr.Shown[0];
        content.Matrix.GetLength(0).Should().BeGreaterThan(21);
        content.Warning.Should().Contain("full access");
        content.Caption.Should().Contain("http://192.168.0.5:8765/mcp").And.Contain("http://10.0.0.2:8765/mcp");
        content.CloseText.Should().Be("Close");
        $"{content.Title}{content.Warning}{content.Caption}{content.CloseText}".Should().NotContain("abcdefgh-token");
        _clipboard.Should().BeEmpty("the token must not be copied by showing the code");

        _qr.Closed.SetResult(); // the user closes the code
        await press;
    }

    [Fact]
    public async Task ShowQr_ServerOff_ShowsAMessageBox_AndNoCode()
    {
        _server.Setup(s => s.GetAccess()).Returns(McpAccess.Unavailable(McpAccessState.ServerOff));
        Choose(McpTokenSettingsItem.ShowQr);

        await Token().OnPressedAsync();

        _qr.Shown.Should().BeEmpty();
        _dialogs.Verify(d => d.ShowMessageBoxAsync("MCP token", It.Is<string>(m => m.Contains("not running")), "Ok", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ShowQr_NoAddress_ShowsAMessageBox_AndNoCode()
    {
        _server.Setup(s => s.GetAccess()).Returns(McpAccess.Unavailable(McpAccessState.NoAddress));
        Choose(McpTokenSettingsItem.ShowQr);

        await Token().OnPressedAsync();

        _qr.Shown.Should().BeEmpty();
        _dialogs.Verify(d => d.ShowMessageBoxAsync("MCP token", It.Is<string>(m => m.Contains("network address")), "Ok", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ShowQr_ClosesOnStatusChange_AndStopsListeningAfterwards()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var press = Token().OnPressedAsync();
        SpinWait.SpinUntil(() => _qr.Shown.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();

        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty); // server off, port change or new token

        await press.WaitAsync(TimeSpan.FromSeconds(5));
        _qr.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task ShowQr_StatusChangeWhileTheAccessIsRead_ShowsNoStaleCode()
    {
        // e.g. a token regenerated by another session between reading the access and showing it
        _server.Setup(s => s.GetAccess()).Returns(() =>
        {
            _server.Raise(x => x.StatusChanged += null, EventArgs.Empty);
            return McpAccess.Available("http://192.168.0.5:8765/mcp", [], Payload);
        });
        Choose(McpTokenSettingsItem.ShowQr);

        await Token().OnPressedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        _qr.Shown.Should().BeEmpty();
    }

    [Fact]
    public async Task ShowQr_ClosesWhenThePageDisappears()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var row = Token();
        row.Attach();
        var press = row.OnPressedAsync();
        SpinWait.SpinUntil(() => _qr.Shown.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();

        row.Detach();

        await press.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ShowQr_CoveringPresenter_StaysOpenWhenTheRowDetaches_AndClosesOnStatusChange()
    {
        // a MAUI modal page hides the settings page, which detaches the rows: that must not close the code
        Choose(McpTokenSettingsItem.ShowQr);
        var row = Token();
        row.Attach();
        _qr.Covers = true;
        _qr.OnShown = row.Detach;
        var press = row.OnPressedAsync();
        SpinWait.SpinUntil(() => _qr.Shown.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        await Task.Delay(100);

        _qr.Token.IsCancellationRequested.Should().BeFalse();
        press.IsCompleted.Should().BeFalse();

        row.Attach(); // the page comes back (e.g. activity recreated) while the code is still shown
        row.Detach();
        _qr.Token.IsCancellationRequested.Should().BeFalse();

        _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);

        await press.WaitAsync(TimeSpan.FromSeconds(5));
        _qr.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task ShowQr_CoveringPresenter_ClosesAfterTheTimeoutEvenWithoutAPage()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var row = Token();
        row.QrTimeout = TimeSpan.FromMilliseconds(100);
        _qr.Covers = true;
        _qr.OnShown = row.Detach;

        await row.OnPressedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        _qr.Shown.Should().HaveCount(1);
    }

    [Fact]
    public async Task ShowQr_NonCoveringPresenter_ClosesWhenTheRowDetaches()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var row = Token();
        row.Attach();
        _qr.Covers = false;
        _qr.OnShown = row.Detach;

        await row.OnPressedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        _qr.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task ShowQr_DoubleTap_ShowsOneCode_AndAllowsTheNextOneAfterwards()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var row = Token();
        var first = row.OnPressedAsync();
        SpinWait.SpinUntil(() => _qr.Shown.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();

        await row.OnPressedAsync().WaitAsync(TimeSpan.FromSeconds(5)); // second tap while the first code is shown: ignored
        _qr.Shown.Should().HaveCount(1);

        _qr.Closed.SetResult();
        await first;
        _qr.Closed = new TaskCompletionSource(); // the fake is reusable
        var next = row.OnPressedAsync();
        SpinWait.SpinUntil(() => _qr.Shown.Count == 2, TimeSpan.FromSeconds(5)).Should().BeTrue();
        _qr.Closed.SetResult();
        await next;
    }

    [Fact]
    public async Task ShowQr_DoesNotLeakTheStatusSubscription_AndALateStatusEventIsHarmless()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var press = Token().OnPressedAsync();
        SpinWait.SpinUntil(() => _qr.Shown.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        _qr.Closed.SetResult();
        await press;

        _server.VerifyAdd(s => s.StatusChanged += It.IsAny<EventHandler>(), Times.Once);
        _server.VerifyRemove(s => s.StatusChanged -= It.IsAny<EventHandler>(), Times.Once);
        var late = () => _server.Raise(s => s.StatusChanged += null, EventArgs.Empty);
        late.Should().NotThrow();
    }

    [Fact]
    public async Task ShowQr_ClosesAfterTheTimeout()
    {
        Choose(McpTokenSettingsItem.ShowQr);
        var row = Token();
        row.QrTimeout = TimeSpan.FromMilliseconds(50);

        await row.OnPressedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        _qr.Shown.Should().HaveCount(1);
    }

    [Fact]
    public void ShowQr_DefaultTimeoutIs120Seconds()
    {
        Token().QrTimeout.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Fact]
    public async Task OtherEntriesAndCancel_NeverShowACode()
    {
        foreach (var entry in new[] { McpTokenSettingsItem.CopyToken, McpTokenSettingsItem.CopyCommand, McpTokenSettingsItem.Regenerate })
        {
            Choose(entry);
            await Token().OnPressedAsync();
        }

        _dialogs.Setup(d => d.ShowSelectionDialogAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SelectionDialogResult<string>(false, string.Empty));
        await Token().OnPressedAsync();

        _qr.Shown.Should().BeEmpty();
        _server.Verify(s => s.GetAccess(), Times.Never);
    }

    [Fact]
    public async Task GermanCulture_ShowQr_UsesGermanTexts()
    {
        _culture = CultureInfo.GetCultureInfo("de");
        Choose("QR-Code anzeigen");
        var press = Token().OnPressedAsync();
        SpinWait.SpinUntil(() => _qr.Shown.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();

        _qr.Shown[0].Warning.Should().Contain("vollen Zugriff");
        _qr.Shown[0].Caption.Should().StartWith("Adresse: ");
        _qr.Shown[0].CloseText.Should().Be("Schlie\u00dfen");

        _qr.Closed.SetResult();
        await press;
    }
}
