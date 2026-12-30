// Settings row "MCP trace buffer": number of trace entries kept in memory.
using System;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Lets the user choose the trace buffer size (500 / 2000 / 10000 entries). Applying empties the buffers.
/// </summary>
public sealed class McpBufferSettingsItem : McpSettingsItemBase
{
    /// <summary>
    /// The selectable capacities.
    /// </summary>
    public static readonly int[] Capacities = [500, 2000, 10000];

    private readonly IDialogService _dialogService;
    private readonly ITranslationService _translationService;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="server">The server service.</param>
    /// <param name="dialogService">Shows the selection dialog.</param>
    /// <param name="translationService">Translates dialog texts.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public McpBufferSettingsItem(IMcpServerService server, IDialogService dialogService, ITranslationService translationService, McpTexts texts, Action<Action> dispatch)
        : base(server, texts, dispatch)
    {
        _dialogService = dialogService;
        _translationService = translationService;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MCP trace buffer");

    /// <inheritdoc />
    public override int Order => 230;

    /// <summary>
    /// The trace buffer size is rarely changed: it goes into the "Advanced" sub-area.
    /// </summary>
    public override bool IsAdvanced => true;

    /// <inheritdoc />
    public override string Value => Server.TraceCapacity.ToString();

    /// <inheritdoc />
    protected internal override async Task OnPressedAsync()
    {
        var result = await _dialogService.ShowSelectionDialogAsync(
            Capacities.Select(c => c.ToString()).ToArray(),
            TitleKey,
            _translationService.Translate("Cancel"),
            DisappearingToken);

        if (result.IsOk && int.TryParse(result.SelectedItem, out var capacity) && Capacities.Contains(capacity))
        {
            Server.SetTraceCapacity(capacity);
            RaiseChanged();
        }
    }
}
