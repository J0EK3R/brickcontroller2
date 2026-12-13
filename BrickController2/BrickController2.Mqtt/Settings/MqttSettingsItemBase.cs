// Common base of the MQTT rows on the settings page: group, ordering, status subscription, dialog cancellation.
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.Mqtt.Connection;
using BrickController2.UI.Commands;
using BrickController2.UI.Services.Settings;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Base class of the MQTT settings rows. All rows share the group id <see cref="MqttGroupId"/> (a group of its own,
/// positioned after the built-in groups by their <see cref="ISettingsItem.Order"/> of 300 and more).
/// </summary>
public abstract class MqttSettingsItemBase : ISettingsItem
{
    /// <summary>
    /// Group id and (untranslated) header text of the MQTT rows.
    /// </summary>
    public const string MqttGroupId = "MQTT";

    private readonly Action<Action> _dispatch;
    private CancellationTokenSource? _attachedTokenSource;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="client">The client service the row shows and controls.</param>
    /// <param name="dispatch">Runs an action on the UI thread (status changes arrive on background threads).</param>
    protected MqttSettingsItemBase(IMqttClientService client, Action<Action> dispatch)
    {
        Client = client;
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
    public string GroupId => MqttGroupId;

    /// <inheritdoc />
    public abstract int Order { get; }

    /// <summary>
    /// The client service.
    /// </summary>
    protected IMqttClientService Client { get; }

    /// <summary>
    /// Token cancelled when the page disappears (closes open dialogs); never cancelled while not attached.
    /// </summary>
    protected CancellationToken DisappearingToken => _attachedTokenSource?.Token ?? default;

    /// <inheritdoc />
    public virtual void Attach()
    {
        _attachedTokenSource?.Cancel();
        _attachedTokenSource = new CancellationTokenSource();
        Client.StatusChanged += OnStatusChanged;
    }

    /// <inheritdoc />
    public virtual void Detach()
    {
        Client.StatusChanged -= OnStatusChanged;
        _attachedTokenSource?.Cancel();
        _attachedTokenSource = null;
    }

    /// <summary>
    /// Tells the UI that value and status text changed.
    /// </summary>
    protected void RaiseChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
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

    // Status events come from background threads: marshal to the UI thread before raising property changes.
    private void OnStatusChanged(object? sender, EventArgs e) => _dispatch(RaiseChanged);
}
