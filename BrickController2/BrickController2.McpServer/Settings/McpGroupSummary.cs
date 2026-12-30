// One-line summary of the MCP group on the settings page, shown below the header while the group is collapsed.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.UI.Services.Settings;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Summary of the MCP group: "off", or "on · :8765" plus a warning when the control features are allowed
/// (e.g. "on · :8765 · control allowed ⚠"). Registered in Autofac as <see cref="ISettingsGroupSummary"/>.
/// </summary>
public sealed class McpGroupSummary : ISettingsGroupSummary
{
    /// <summary>
    /// Separates the parts of the summary.
    /// </summary>
    public const string Separator = " \u00B7 ";

    private readonly IMcpServerService _server;
    private readonly IMcpControlSettings? _control;
    private readonly McpTexts _texts;
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the summary.
    /// </summary>
    /// <param name="server">The server service (on/off, port, state).</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread (the server and the switches change on other threads).</param>
    /// <param name="control">The control switches; <c>null</c> when the control features are not part of the app.</param>
    public McpGroupSummary(IMcpServerService server, McpTexts texts, Action<Action> dispatch, IMcpControlSettings? control = null)
    {
        _server = server;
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
            if (!_server.IsEnabled)
            {
                return _texts.Get("SummaryOff");
            }

            var parts = new List<string> { _texts.Get("SummaryOn"), $":{_server.Port}" };
            if (_server.Status.State == McpServerState.Error)
            {
                parts.Add(_texts.Get("SummaryError"));
            }

            // raw send implies control, so only the stronger permission is named
            if (_control?.EffectiveRaw == true)
            {
                parts.Add(_texts.Get("SummaryRaw"));
            }
            else if (_control?.AllowControl == true)
            {
                parts.Add(_texts.Get("SummaryControl"));
            }

            return string.Join(Separator, parts);
        }
    }

    /// <inheritdoc />
    public void Attach()
    {
        _server.StatusChanged += OnChanged;
        if (_control != null)
        {
            _control.Changed += OnChanged;
        }
    }

    /// <inheritdoc />
    public void Detach()
    {
        _server.StatusChanged -= OnChanged;
        if (_control != null)
        {
            _control.Changed -= OnChanged;
        }
    }

    // Events come from background threads: marshal to the UI thread before raising the property change.
    private void OnChanged(object? sender, EventArgs e)
        => _dispatch(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary))));
}
