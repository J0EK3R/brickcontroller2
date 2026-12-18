// Settings row "MCP token": copy the token / the claude command, or regenerate the token.
using System;
using System.Threading.Tasks;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using System.Collections.Generic;
using System.Linq;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Pressing the row opens a selection: copy the token, copy the complete <c>claude mcp add</c> command, or regenerate
/// the token (which disconnects all clients).
/// </summary>
public sealed class McpTokenSettingsItem : McpSettingsItemBase
{
    /// <summary>
    /// Selection entry: copy the token.
    /// </summary>
    public const string CopyToken = "Copy token";

    /// <summary>
    /// Selection entry: copy the claude command.
    /// </summary>
    public const string CopyCommand = "Copy claude command";

    /// <summary>
    /// Selection entry: create a new token.
    /// </summary>
    public const string Regenerate = "Regenerate token";

    private readonly IDialogService _dialogService;
    private readonly ITranslationService _translationService;
    private readonly Func<string, Task> _copyToClipboard;
    private string _prefix = "-"; // cached: reading the token may block on SecureStorage, never do that in a getter

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="server">The server service.</param>
    /// <param name="dialogService">Shows the dialogs.</param>
    /// <param name="translationService">Translates dialog texts.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    /// <param name="copyToClipboard">Puts text on the clipboard.</param>
    public McpTokenSettingsItem(
        IMcpServerService server,
        IDialogService dialogService,
        ITranslationService translationService,
        McpTexts texts,
        Action<Action> dispatch,
        Func<string, Task> copyToClipboard)
        : base(server, texts, dispatch)
    {
        _dialogService = dialogService;
        _translationService = translationService;
        _copyToClipboard = copyToClipboard;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MCP token");

    /// <inheritdoc />
    public override int Order => 220;

    /// <summary>
    /// Only the first characters (cached, see <see cref="RefreshPrefixAsync"/>); the complete token is never shown on the page. While the server is off no token exists yet.
    /// </summary>
    public override string Value => _prefix;

    /// <inheritdoc />
    public override void Attach()
    {
        base.Attach();
        Server.StatusChanged += OnServerStatusChanged;
        _ = RefreshPrefixAsync();
    }

    /// <inheritdoc />
    public override void Detach()
    {
        Server.StatusChanged -= OnServerStatusChanged;
        base.Detach();
    }

    /// <summary>
    /// Reads the token on a worker thread and updates the cached prefix shown by <see cref="Value"/>.
    /// </summary>
    internal async Task RefreshPrefixAsync()
    {
        _prefix = await Task.Run(() => Server.IsEnabled ? Server.Token[..4] + "..." : "-");
        Dispatch(RaiseChanged);
    }

    private void OnServerStatusChanged(object? sender, EventArgs e) => _ = RefreshPrefixAsync();

    /// <inheritdoc />
    protected internal override async Task OnPressedAsync()
    {
        // The picker shows translated entries; map the selected text back to the (English) constants.
        var entries = new[] { CopyToken, CopyCommand, Regenerate }.ToDictionary(Texts.Get);
        var result = await _dialogService.ShowSelectionDialogAsync(
            entries.Keys.ToArray(),
            TitleKey,
            _translationService.Translate("Cancel"),
            DisappearingToken);

        if (!result.IsOk)
        {
            return;
        }

        switch (entries.GetValueOrDefault(result.SelectedItem))
        {
            case CopyToken:
                await _copyToClipboard(Server.Token);
                break;
            case CopyCommand:
                await _copyToClipboard(Server.BuildClaudeCommand());
                break;
            case Regenerate:
                Server.RegenerateToken();
                await RefreshPrefixAsync();
                break;
        }
    }
}
