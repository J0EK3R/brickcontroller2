// Settings row "MQTT password": stored in the secret store, shown as dots.
using System;
using System.Threading.Tasks;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Password row. The dialog service has no masked input, so the dialog shows the password as plain text while it is typed;
/// the row itself only shows dots. The current password is never put into the dialog.
/// </summary>
public sealed class MqttPasswordSettingsItem : MqttTextSettingsItemBase
{
    private readonly ISecretStore _secrets;
    private bool _hasPassword; // cached: reading the store may block, never do that in a getter

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="secrets">Password storage.</param>
    /// <param name="client">The client service.</param>
    /// <param name="dialogService">Shows the input dialog.</param>
    /// <param name="translationService">Translates the shared dialog words (Ok / Cancel).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MqttPasswordSettingsItem(ISecretStore secrets, IMqttClientService client, IDialogService dialogService, ITranslationService translationService, MqttTexts texts, Action<Action> dispatch)
        : base(client, dialogService, translationService, texts, dispatch)
    {
        _secrets = secrets;
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MQTT password");

    /// <inheritdoc />
    public override int Order => 340;

    /// <inheritdoc />
    public override string Value => _hasPassword ? "********" : "-";

    /// <inheritdoc />
    protected override string CurrentText => string.Empty;

    /// <inheritdoc />
    public override void Attach()
    {
        base.Attach();
        _ = RefreshAsync();
    }

    /// <inheritdoc />
    protected override async Task StoreAsync(string text)
    {
        // An empty text removes the password.
        await Task.Run(() => _secrets.Write(text));
        _hasPassword = text.Length > 0;
    }

    // Reads the store on the thread pool and refreshes the dots.
    private async Task RefreshAsync()
    {
        try
        {
            _hasPassword = await Task.Run(() => !string.IsNullOrEmpty(_secrets.Read()));
            Dispatch(RaiseChanged);
        }
        catch (Exception)
        {
            // keep the dash: a storage problem is reported when the client tries to connect
        }
    }
}
