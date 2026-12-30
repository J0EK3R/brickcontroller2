// One-line summary of the MQTT group on the settings page, shown below the header while the group is collapsed.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using BrickController2.UI.Services.Settings;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Summary of the MQTT group: "off", or "on · broker" plus the connection state and a warning when MQTT may control the devices
/// (e.g. "on · mosquitto:1883 · connected · control allowed ⚠"). Registered in Autofac as <see cref="ISettingsGroupSummary"/>.
/// </summary>
public sealed class MqttGroupSummary : ISettingsGroupSummary
{
    /// <summary>
    /// Separates the parts of the summary.
    /// </summary>
    public const string Separator = " \u00B7 ";

    private readonly IMqttClientService _client;
    private readonly IMqttSettings _settings;
    private readonly IMqttControlSettings? _control;
    private readonly MqttTexts _texts;
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the summary.
    /// </summary>
    /// <param name="client">The client service (on/off and connection state).</param>
    /// <param name="settings">The MQTT settings (broker).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread (the client changes on other threads).</param>
    /// <param name="control">The control switch; <c>null</c> when the control source is not part of the app.</param>
    public MqttGroupSummary(IMqttClientService client, IMqttSettings settings, MqttTexts texts, Action<Action> dispatch, IMqttControlSettings? control = null)
    {
        _client = client;
        _settings = settings;
        _texts = texts;
        _dispatch = dispatch;
        _control = control;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public string GroupId => _texts.GroupHeader;

    /// <inheritdoc />
    public string Summary
    {
        get
        {
            if (!_client.IsEnabled)
            {
                return _texts.Get("SummaryOff");
            }

            var broker = _settings.Broker.Length > 0 ? _settings.Broker : "-";
            var parts = new List<string> { _texts.Get("SummaryOn"), broker };

            // only the states worth a word: a running connection or a problem
            var state = _client.Status.State;
            if (state == MqttState.Connected)
            {
                parts.Add(_texts.Get("SummaryConnected"));
            }
            else if (state == MqttState.Error)
            {
                parts.Add(_texts.Get("SummaryError"));
            }

            if (_control?.AllowControl == true)
            {
                parts.Add(_texts.Get("SummaryControl"));
            }

            return string.Join(Separator, parts);
        }
    }

    /// <inheritdoc />
    public void Attach() => _client.StatusChanged += OnChanged;

    /// <inheritdoc />
    public void Detach() => _client.StatusChanged -= OnChanged;

    // The client raises from background threads: marshal to the UI thread before raising the property change.
    private void OnChanged(object? sender, EventArgs e)
        => _dispatch(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary))));
}
