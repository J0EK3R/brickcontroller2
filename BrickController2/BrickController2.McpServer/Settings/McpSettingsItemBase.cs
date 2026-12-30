// Common base of the MCP rows on the settings page: group, ordering, status subscription, dialog cancellation.
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.UI.Commands;
using BrickController2.UI.Services.Settings;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Base class of the MCP settings rows. All rows share the group id <see cref="GroupId"/> (the translated header text) (a group of its own,
/// positioned after the built-in groups by their <see cref="ISettingsItem.Order"/> of 200 and more).
/// </summary>
public abstract class McpSettingsItemBase : ISettingsItem
{
    private readonly Action<Action> _dispatch;
    private CancellationTokenSource? _attachedTokenSource;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="server">The server service the row shows and controls.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread (status changes arrive on background threads).</param>
    protected McpSettingsItemBase(IMcpServerService server, McpTexts texts, Action<Action> dispatch)
    {
        Server = server;
        Texts = texts;
        _dispatch = dispatch;
        Command = new SafeCommand(OnPressedAsync);
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public abstract string TitleKey { get; }

    /// <inheritdoc />
    public virtual string Value => string.Empty;

    /// <inheritdoc />
    public virtual string Status => string.Empty;

    /// <inheritdoc />
    public ICommand Command { get; }

    /// <inheritdoc />
    public string GroupId => Texts.GroupHeader;

    /// <summary>
    /// Whether the row is shown: the dependent rows (port, token, ...) are hidden while the server is switched off.
    /// The on/off switch itself overrides this and stays visible.
    /// </summary>
    public virtual bool IsVisible => Server.IsEnabled;

    /// <summary>
    /// Whether the row sits in the collapsed "Advanced" sub-area of the group; none of the basic rows does.
    /// </summary>
    public virtual bool IsAdvanced => false;

    /// <inheritdoc />
    public abstract int Order { get; }

    /// <summary>
    /// The server service.
    /// </summary>
    protected IMcpServerService Server { get; }

    /// <summary>
    /// Translator of the module texts.
    /// </summary>
    protected McpTexts Texts { get; }

    /// <summary>
    /// Token cancelled when the page disappears (closes open dialogs); never cancelled while not attached.
    /// </summary>
    protected CancellationToken DisappearingToken => _attachedTokenSource?.Token ?? default;

    /// <inheritdoc />
    public virtual void Attach()
    {
        _attachedTokenSource?.Cancel();
        _attachedTokenSource = new CancellationTokenSource();
        Server.StatusChanged += OnStatusChanged;
    }

    /// <inheritdoc />
    public virtual void Detach()
    {
        Server.StatusChanged -= OnStatusChanged;
        _attachedTokenSource?.Cancel();
        _attachedTokenSource = null;
    }

    /// <summary>
    /// Tells the UI that value, status text and visibility changed.
    /// </summary>
    protected void RaiseChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        // the server was switched on or off: the dependent rows appear or disappear
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
    }

    /// <summary>
    /// Runs an action on the UI thread.
    /// </summary>
    /// <param name="action">The action to run.</param>
    protected void Dispatch(Action action) => _dispatch(action);

    /// <summary>
    /// Executed when the row button is pressed; rows without a button keep the default.
    /// </summary>
    protected internal virtual Task OnPressedAsync() => Task.CompletedTask;

    // Server events come from background threads: marshal to the UI thread before raising property changes.
    private void OnStatusChanged(object? sender, EventArgs e) => _dispatch(RaiseChanged);
}
