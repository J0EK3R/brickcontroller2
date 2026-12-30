// Settings row "MCP server": the on/off switch.
using System;
using System.ComponentModel;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Localization;
using BrickController2.UI.Services.Settings;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Switch that enables the MCP server (default off). Toggling starts or stops the HTTP server.
/// </summary>
public sealed class McpEnabledSettingsItem : McpSettingsItemBase, ISettingsToggleItem
{
    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="server">The server service.</param>
    /// <param name="texts">Translator of the module texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public McpEnabledSettingsItem(IMcpServerService server, McpTexts texts, Action<Action> dispatch)
        : base(server, texts, dispatch)
    {
    }

    /// <inheritdoc />
    public override string TitleKey => Texts.Get("MCP server");

    /// <inheritdoc />
    public override int Order => 200;

    /// <summary>
    /// The master switch is always shown, the other rows depend on it.
    /// </summary>
    public override bool IsVisible => true;

    /// <inheritdoc />
    public bool IsToggled
    {
        get => Server.IsEnabled;
        set
        {
            if (Server.IsEnabled == value)
            {
                return;
            }

            // Starting/stopping runs in the background; errors surface in the status line of the port row.
            _ = Server.SetEnabledAsync(value);
        }
    }
}
