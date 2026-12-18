// Base of the rows that edit one text through an input dialog (broker, user, password, prefix, client id).
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// A row whose button opens a text input dialog. Derived rows say which text is shown, which texts are valid
/// and where the new text is stored; the base applies the change by restarting the client.
/// </summary>
public abstract class MqttTextSettingsItemBase : MqttSettingsItemBase
{
    private readonly IDialogService _dialogService;
    private readonly ITranslationService _translationService;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the input dialog.</param>
    /// <param name="translationService">Translates the shared dialog words (Ok / Cancel).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    protected MqttTextSettingsItemBase(IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, texts, dispatch)
    {
        _dialogService = dialogService;
        _translationService = translationService;
    }

    /// <summary>
    /// The text the dialog starts with.
    /// </summary>
    protected abstract string CurrentText { get; }

    /// <summary>
    /// Whether the user may confirm this text.
    /// </summary>
    /// <param name="text">The typed text.</param>
    protected virtual bool IsValid(string text) => true;

    /// <summary>
    /// Stores the confirmed text (may be slow, runs before the restart).
    /// </summary>
    /// <param name="text">The confirmed text.</param>
    protected abstract Task StoreAsync(string text);

    /// <inheritdoc />
    protected internal override async Task OnPressedAsync()
    {
        var result = await _dialogService.ShowInputDialogAsync(
            CurrentText,
            TitleKey,
            _translationService.Translate("Ok"),
            _translationService.Translate("Cancel"),
            KeyboardType.Text,
            IsValid,
            DisappearingToken);

        if (result.IsOk && IsValid(result.Result))
        {
            await StoreAsync(result.Result.Trim());
            await Client.RestartAsync();
            RaiseChanged();
        }
    }
}
