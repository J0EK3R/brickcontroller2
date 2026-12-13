// Base of the rows that pick one value of an enum from a selection dialog (TLS mode, log level).
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// A row whose button opens a selection dialog with a fixed list of choices; the choice texts double as translation keys.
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
    /// <param name="translationService">Translates dialog texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    protected MqttChoiceSettingsItemBase(IMqttClientService client, IDialogService dialogService, ITranslationService translationService, Action<Action> dispatch)
        : base(client, dispatch)
    {
        _dialogService = dialogService;
        _translationService = translationService;
    }

    /// <summary>
    /// The current choice.
    /// </summary>
    protected abstract T Current { get; set; }

    /// <summary>
    /// Text of a choice (untranslated English).
    /// </summary>
    /// <param name="choice">The choice.</param>
    protected abstract string Describe(T choice);

    /// <inheritdoc />
    public sealed override string Value => _translationService.Translate(Describe(Current));

    /// <inheritdoc />
    protected internal override async Task OnPressedAsync()
    {
        var choices = Enum.GetValues<T>();
        var names = new string[choices.Length];
        for (var i = 0; i < choices.Length; i++)
        {
            names[i] = _translationService.Translate(Describe(choices[i]));
        }

        var result = await _dialogService.ShowSelectionDialogAsync(
            names,
            _translationService.Translate(TitleKey),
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
