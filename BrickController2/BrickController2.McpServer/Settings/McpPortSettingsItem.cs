// Settings row "MCP port": port number plus the status line with the URL or the error.
using System;
using System.Threading.Tasks;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Shows the port and the server status (URL while running, error text on failure); pressing it changes the port.
/// </summary>
public sealed class McpPortSettingsItem : McpSettingsItemBase
{
    private readonly IDialogService _dialogService;
    private readonly ITranslationService _translationService;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="server">The server service.</param>
    /// <param name="dialogService">Shows the input dialog.</param>
    /// <param name="translationService">Translates dialog texts.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public McpPortSettingsItem(IMcpServerService server, IDialogService dialogService, ITranslationService translationService, McpTexts texts, Action<Action> dispatch)
        : base(server, texts, dispatch)
    {
        _dialogService = dialogService;
        _translationService = translationService;
    }

    /// <inheritdoc />
    public override void Attach()
    {
        base.Attach();
        // the status line shows the address read at the server start: refresh it when the page opens (off the UI thread)
        _ = Task.Run(Server.RefreshAddress);
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MCP port");

    /// <inheritdoc />
    public override int Order => 210;

    /// <inheritdoc />
    public override string Value => Server.Port.ToString();

    /// <inheritdoc />
    public override string Status
    {
        get
        {
            var status = Server.Status;
            return status.State switch
            {
                McpServerState.Running => status.Url ?? string.Empty,
                McpServerState.Starting => Texts.Get("Starting..."),
                McpServerState.Error => Texts.Format("Error: {0}", status.Error ?? string.Empty),
                _ => string.Empty,
            };
        }
    }

    /// <inheritdoc />
    protected internal override async Task OnPressedAsync()
    {
        var result = await _dialogService.ShowInputDialogAsync(
            Server.Port.ToString(),
            TitleKey,
            _translationService.Translate("Ok"),
            _translationService.Translate("Cancel"),
            KeyboardType.Numeric,
            text => int.TryParse(text, out var port) && McpSettings.IsValidPort(port),
            DisappearingToken);

        if (result.IsOk && int.TryParse(result.Result, out var newPort) && McpSettings.IsValidPort(newPort) && newPort != Server.Port)
        {
            await Server.SetPortAsync(newPort);
            RaiseChanged();
        }
    }
}
