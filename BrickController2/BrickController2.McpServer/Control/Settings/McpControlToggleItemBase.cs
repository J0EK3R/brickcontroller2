// Common base of the two control switches on the settings page.
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.McpServer.Settings;
using BrickController2.UI.Commands;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;

namespace BrickController2.McpServer.Control.Settings;

/// <summary>
/// A toggle row that asks for confirmation before it is switched on. The switch only stays on after "yes"; on "no" (or
/// when the dialog is cancelled) the row announces the old value so the switch snaps back. Switching off needs no
/// confirmation and takes effect at once.
/// </summary>
public abstract class McpControlToggleItemBase : ISettingsToggleItem
{
    private readonly IMcpControlSettings _settings;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _translation;
    private readonly Action<Action> _dispatch;
    private CancellationTokenSource? _attached;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The switches.</param>
    /// <param name="dialogs">Shows the confirmation.</param>
    /// <param name="translation">Translates the dialog texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread (the switches can change on other threads).</param>
    protected McpControlToggleItemBase(IMcpControlSettings settings, IDialogService dialogs, ITranslationService translation, Action<Action> dispatch)
    {
        _settings = settings;
        _dialogs = dialogs;
        _translation = translation;
        _dispatch = dispatch;
        Command = new SafeCommand(() => Task.CompletedTask);
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public abstract string TitleKey { get; }

    /// <inheritdoc />
    public abstract int Order { get; }

    /// <inheritdoc />
    public string GroupId => McpSettingsItemBase.McpGroupId;

    /// <inheritdoc />
    public string Value => string.Empty;

    /// <inheritdoc />
    public string Status => string.Empty;

    /// <inheritdoc />
    public ICommand Command { get; }

    /// <inheritdoc />
    public bool IsToggled
    {
        get => ReadSwitch(_settings);
        set => _ = SetToggledAsync(value);
    }

    /// <summary>
    /// Text of the confirmation question (untranslated key).
    /// </summary>
    protected abstract string ConfirmationText { get; }

    /// <summary>
    /// Reads the switch this row shows.
    /// </summary>
    /// <param name="settings">The switches.</param>
    protected abstract bool ReadSwitch(IMcpControlSettings settings);

    /// <summary>
    /// Writes the switch this row controls.
    /// </summary>
    /// <param name="settings">The switches.</param>
    /// <param name="value">The new value.</param>
    protected abstract void WriteSwitch(IMcpControlSettings settings, bool value);

    /// <inheritdoc />
    public void Attach()
    {
        _attached?.Cancel();
        _attached = new CancellationTokenSource();
        _settings.Changed += OnSettingsChanged;
        RaiseToggled();
    }

    /// <inheritdoc />
    public void Detach()
    {
        _settings.Changed -= OnSettingsChanged;
        _attached?.Cancel();
        _attached = null;
    }

    /// <summary>
    /// Applies a switch change (the testable core of the setter).
    /// </summary>
    /// <param name="value">The requested value.</param>
    internal async Task SetToggledAsync(bool value)
    {
        if (ReadSwitch(_settings) == value)
        {
            return;
        }

        if (!value)
        {
            WriteSwitch(_settings, false);
            return;
        }

        var confirmed = false;
        try
        {
            confirmed = await _dialogs.ShowQuestionDialogAsync(
                _translation.Translate(TitleKey),
                _translation.Translate(ConfirmationText),
                _translation.Translate("Yes"),
                _translation.Translate("No"),
                _attached?.Token ?? default);
        }
        catch (OperationCanceledException)
        {
            // The page disappeared while the question was open: treat as "no".
        }

        if (confirmed)
        {
            WriteSwitch(_settings, true);
        }
        else
        {
            // Snap the switch back.
            RaiseToggled();
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => _dispatch(RaiseToggled);

    private void RaiseToggled() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsToggled)));
}

/// <summary>
/// Row "MCP allow control".
/// </summary>
public sealed class McpAllowControlSettingsItem : McpControlToggleItemBase
{
    /// <summary>
    /// Creates the row.
    /// </summary>
    public McpAllowControlSettingsItem(IMcpControlSettings settings, IDialogService dialogs, ITranslationService translation, Action<Action> dispatch)
        : base(settings, dialogs, translation, dispatch)
    {
    }

    /// <inheritdoc />
    public override string TitleKey => "MCP allow control";

    /// <inheritdoc />
    public override int Order => 240;

    /// <inheritdoc />
    protected override string ConfirmationText =>
        "Lets the MCP client connect devices and drive motors. Anyone with the token can move your models. Motors stop after at most 10 s without a new command.";

    /// <inheritdoc />
    protected override bool ReadSwitch(IMcpControlSettings settings) => settings.AllowControl;

    /// <inheritdoc />
    protected override void WriteSwitch(IMcpControlSettings settings, bool value) => settings.AllowControl = value;
}

/// <summary>
/// Row "MCP allow raw send" (persisted).
/// </summary>
public sealed class McpAllowRawSettingsItem : McpControlToggleItemBase
{
    /// <summary>
    /// Creates the row.
    /// </summary>
    public McpAllowRawSettingsItem(IMcpControlSettings settings, IDialogService dialogs, ITranslationService translation, Action<Action> dispatch)
        : base(settings, dialogs, translation, dispatch)
    {
    }

    /// <inheritdoc />
    public override string TitleKey => "MCP allow raw send ⚠";

    /// <inheritdoc />
    public override int Order => 250;

    /// <inheritdoc />
    protected override string ConfirmationText =>
        "Sends free telegrams to a connected device. Wrong data can damage a module or its firmware. Firmware update commands are blocked. Needs the control switch and is switched off together with it.";

    /// <inheritdoc />
    protected override bool ReadSwitch(IMcpControlSettings settings) => settings.AllowRaw;

    /// <inheritdoc />
    protected override void WriteSwitch(IMcpControlSettings settings, bool value) => settings.AllowRaw = value;
}
