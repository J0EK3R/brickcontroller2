// Common base of the two control switches on the settings page.
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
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
    private readonly IMcpServerService _server;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _translation;
    private readonly Action<Action> _dispatch;
    private CancellationTokenSource? _attached;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="settings">The switches.</param>
    /// <param name="server">The server service; the row is only shown while the server is on.</param>
    /// <param name="dialogs">Shows the confirmation.</param>
    /// <param name="translation">Translates the shared dialog words (Yes / No).</param>
    /// <param name="texts">Translator of the module texts (title, group header, confirmation).</param>
    /// <param name="dispatch">Runs an action on the UI thread (the switches can change on other threads).</param>
    protected McpControlToggleItemBase(IMcpControlSettings settings, IMcpServerService server, IDialogService dialogs, ITranslationService translation, McpTexts texts, Action<Action> dispatch)
    {
        _settings = settings;
        _server = server;
        Texts = texts;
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
    public string GroupId => Texts.GroupHeader;

    /// <summary>
    /// Whether the row is shown: only while the server is on (a switch of a stopped server has no effect).
    /// </summary>
    public virtual bool IsVisible => _server.IsEnabled;

    /// <summary>
    /// Whether the row sits in the collapsed "Advanced" sub-area of the group.
    /// </summary>
    public virtual bool IsAdvanced => false;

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
    /// Translator of the module texts.
    /// </summary>
    protected McpTexts Texts { get; }

    /// <summary>
    /// Key of the confirmation question in the module resources.
    /// </summary>
    protected abstract string ConfirmationKey { get; }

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
        // the server was switched on or off while the page was not watching
        _server.StatusChanged += OnSettingsChanged;
        RaiseToggled();
    }

    /// <inheritdoc />
    public void Detach()
    {
        _settings.Changed -= OnSettingsChanged;
        _server.StatusChanged -= OnSettingsChanged;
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
                TitleKey,
                Texts.Get(ConfirmationKey),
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

    // The switch value and the visibility may both have changed (server on/off, control switched off clears raw).
    private void RaiseToggled()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsToggled)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
    }
}

/// <summary>
/// Row "MCP allow control".
/// </summary>
public sealed class McpAllowControlSettingsItem : McpControlToggleItemBase
{
    /// <summary>
    /// Creates the row.
    /// </summary>
    public McpAllowControlSettingsItem(IMcpControlSettings settings, IMcpServerService server, IDialogService dialogs, ITranslationService translation, McpTexts texts, Action<Action> dispatch)
        : base(settings, server, dialogs, translation, texts, dispatch)
    {
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MCP allow control");

    /// <inheritdoc />
    public override int Order => 240;

    /// <inheritdoc />
    protected override string ConfirmationKey => "ConfirmControl";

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
    private readonly IMcpControlSettings _settings;

    /// <summary>
    /// Creates the row.
    /// </summary>
    public McpAllowRawSettingsItem(IMcpControlSettings settings, IMcpServerService server, IDialogService dialogs, ITranslationService translation, McpTexts texts, Action<Action> dispatch)
        : base(settings, server, dialogs, translation, texts, dispatch)
    {
        _settings = settings;
    }

    /// <summary>
    /// Raw send needs the control switch: the row is hidden while control is not allowed (turning control off clears raw).
    /// </summary>
    public override bool IsVisible => base.IsVisible && _settings.AllowControl;

    /// <summary>
    /// Raw send is risky and rarely used: it goes into the "Advanced" sub-area.
    /// </summary>
    public override bool IsAdvanced => true;

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MCP allow raw send ⚠");

    /// <inheritdoc />
    public override int Order => 250;

    /// <inheritdoc />
    protected override string ConfirmationKey => "ConfirmRaw";

    /// <inheritdoc />
    protected override bool ReadSwitch(IMcpControlSettings settings) => settings.AllowRaw;

    /// <inheritdoc />
    protected override void WriteSwitch(IMcpControlSettings settings, bool value) => settings.AllowRaw = value;
}
