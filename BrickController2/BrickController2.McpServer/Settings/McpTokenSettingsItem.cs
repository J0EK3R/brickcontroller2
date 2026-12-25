// Settings row "MCP token": copy the token / the claude command, or regenerate the token.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Access;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using System.Collections.Generic;
using System.Linq;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Pressing the row opens a selection: copy the token, copy the complete <c>claude mcp add</c> command, show the
/// complete access as a QR code, or regenerate the token (which disconnects all clients).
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
    /// Selection entry: show the complete MCP access (URL and token) as a QR code.
    /// </summary>
    public const string ShowQr = "Show QR code";

    /// <summary>
    /// Selection entry: create a new token.
    /// </summary>
    public const string Regenerate = "Regenerate token";

    private readonly IDialogService _dialogService;
    private readonly ITranslationService _translationService;
    private readonly Func<string, Task> _copyToClipboard;
    private readonly IMcpQrPresenter _qrPresenter;
    private int _qrActive; // 1 while a code is being prepared or shown (double taps must not stack two modal pages)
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
    /// <param name="qrPresenter">Shows the QR code of the access.</param>
    public McpTokenSettingsItem(
        IMcpServerService server,
        IDialogService dialogService,
        ITranslationService translationService,
        McpTexts texts,
        Action<Action> dispatch,
        Func<string, Task> copyToClipboard,
        IMcpQrPresenter qrPresenter)
        : base(server, texts, dispatch)
    {
        _dialogService = dialogService;
        _translationService = translationService;
        _copyToClipboard = copyToClipboard;
        _qrPresenter = qrPresenter;
    }

    /// <summary>
    /// How long a QR code stays on the screen before it closes by itself.
    /// </summary>
    internal TimeSpan QrTimeout { get; set; } = TimeSpan.FromSeconds(120);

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
        var entries = new[] { CopyToken, CopyCommand, ShowQr, Regenerate }.ToDictionary(Texts.Get);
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
            case ShowQr:
                await ShowQrAsync();
                break;
            case Regenerate:
                Server.RegenerateToken();
                await RefreshPrefixAsync();
                break;
        }
    }

    /// <summary>
    /// Shows the QR code of the access, or explains why there is none. The code closes when the server status changes (off, port
    /// change, new token) and after <see cref="QrTimeout"/>. A presenter that is a dialog ON the settings page also closes when the page
    /// is left; a presenter that covers the page (MAUI modal) must not: showing it detaches the rows by itself.
    /// Nothing here logs or stores the payload.
    /// </summary>
    private async Task ShowQrAsync()
    {
        if (Interlocked.Exchange(ref _qrActive, 1) == 1)
        {
            return; // double tap: one code at a time
        }

        // Covering presenter: independent of the page (its own Detach would cancel us); otherwise linked to the page.
        using var cts = _qrPresenter.CoversSettingsPage
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(DisappearingToken);
        cts.CancelAfter(QrTimeout);

        // Subscribe BEFORE the access is read: a token change in between must still cancel the code.
        void OnChanged(object? sender, EventArgs e)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // the code was closed already; a late status event must not fail the thread that raises it
            }
        }

        Server.StatusChanged += OnChanged;
        try
        {
            // Reading the token and the network interfaces may block: keep it off the UI thread.
            var access = await Task.Run(Server.GetAccess);
            if (access.State != McpAccessState.Ok)
            {
                var key = access.State == McpAccessState.ServerOff ? "QrServerOff" : "QrNoAddress";
                await _dialogService.ShowMessageBoxAsync(TitleKey, Texts.Get(key), _translationService.Translate("Ok"), DisappearingToken);
                return;
            }

            if (cts.IsCancellationRequested)
            {
                return; // the status or token changed while the access was read: it may be stale
            }

            var content = new McpQrContent(
                TitleKey,
                Texts.Get("QrWarning"),
                BuildCaption(access),
                QrMatrix.Encode(access.Payload!),
                Texts.Get("Close"));
            await _qrPresenter.ShowAsync(content, cts.Token);
        }
        finally
        {
            Server.StatusChanged -= OnChanged;
            Volatile.Write(ref _qrActive, 0);
        }
    }

    /// <summary>
    /// The readable address below the code (never the token), plus the other addresses if there are any.
    /// </summary>
    private string BuildCaption(McpAccess access)
    {
        var caption = Texts.Format("QrCaption", access.Url!);
        return access.OtherUrls.Count == 0
            ? caption
            : caption + "\n" + Texts.Format("QrOthers", string.Join(", ", access.OtherUrls));
    }
}
