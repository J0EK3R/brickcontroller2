// Base of the rows that pick one value of an enum from a selection dialog (TLS mode, log level).
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// A row whose button opens a selection dialog with a fixed list of choices; the choice texts are translated by the module.
/// </summary>
/// <typeparam name="T">The enum the row edits.</typeparam>
public abstract class MqttChoiceSettingsItemBase<T> : MqttSettingsItemBase where T : struct, Enum
{
    private readonly IDialogService _dialogService;
    private readonly ITranslationService _translationService;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the selection dialog.</param>
    /// <param name="translationService">Translates the shared dialog words (Ok / Cancel).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    protected MqttChoiceSettingsItemBase(IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, texts, dispatch)
    {
        _dialogService = dialogService;
        _translationService = translationService;
    }

    /// <summary>
    /// The current choice.
    /// </summary>
    protected abstract T Current { get; set; }

    /// <summary>
    /// Translated text of a choice (shown in the row and in the dialog; the choice itself is found by index).
    /// </summary>
    /// <param name="choice">The choice.</param>
    protected abstract string Describe(T choice);

    /// <inheritdoc />
    public sealed override string Value => Describe(Current);

    /// <inheritdoc />
    protected internal override async Task OnPressedAsync()
    {
        var choices = Enum.GetValues<T>();
        var names = new string[choices.Length];
        for (var i = 0; i < choices.Length; i++)
        {
            names[i] = Describe(choices[i]);
        }

        var result = await _dialogService.ShowSelectionDialogAsync(
            names,
            TitleKey,
            _translationService.Translate("Cancel"),
            DisappearingToken);

        var index = result.IsOk ? Array.IndexOf(names, result.SelectedItem) : -1;
        if (index >= 0 && !choices[index].Equals(Current))
        {
            Current = choices[index];
            await Client.RestartAsync();
            RaiseChanged();
        }
    }
}
