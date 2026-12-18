// Maps a page binding context (view model) to the UiPage the MCP tools report.
using System;
using System.Linq;
using BrickController2.UI.ViewModels;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Reads only public members of the view models, like <see cref="MauiUiUsageProbe"/>. Unknown view models are reported
/// by their type name, so new app pages show up without a change here.
/// </summary>
public static class UiPageDescriber
{
    private const string ViewModelSuffix = "PageViewModel";

    /// <summary>
    /// Describes one page.
    /// </summary>
    /// <param name="viewModel">The binding context of the page (may be null).</param>
    /// <param name="modal">Whether the page is modal.</param>
    /// <param name="index">Position in the page list (0 = top).</param>
    public static UiPage Describe(object? viewModel, bool modal, int index)
    {
        var typeName = viewModel?.GetType().Name ?? "(none)";
        return viewModel switch
        {
            SettingsPageViewModel => new UiPage("settings", typeName, modal, index),
            DeviceListPageViewModel => new UiPage("devices", typeName, modal, index),
            DevicePageViewModel p => new UiPage("device", typeName, modal, index, DeviceId: p.Device.Id, DeviceIds: [p.Device.Id]),
            DeviceSettingsPageViewModel p => new UiPage("device_settings", typeName, modal, index, DeviceId: p.Device.Id),
            ChannelSetupPageViewModel p => new UiPage("channel_setup", typeName, modal, index, DeviceId: p.Device.Id, Channel: p.Action.Channel, DeviceIds: [p.Device.Id]),
            CreationPageViewModel p => new UiPage("creation", typeName, modal, index, Creation: p.Creation.Name, CreationId: p.Creation.Id),
            PlayerPageViewModel p => new UiPage("player", typeName, modal, index, Creation: p.Creation.Name, CreationId: p.Creation.Id,
                Profile: ProfileName(p), DeviceIds: p.Creation.GetDeviceIds().Order(StringComparer.Ordinal).ToList()),
            ControllerProfilePageViewModel p => new UiPage("controller_profile", typeName, modal, index, Profile: p.ControllerProfile.Name),
            _ => new UiPage(StripSuffix(typeName), typeName, modal, index),
        };
    }

    // The player page throws when the creation has no profile; the description must never fail.
    private static string? ProfileName(PlayerPageViewModel player)
    {
        try
        {
            return player.ActiveProfile.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // "FooBarPageViewModel" -> "FooBar".
    private static string StripSuffix(string typeName)
        => typeName.EndsWith(ViewModelSuffix, StringComparison.Ordinal) ? typeName[..^ViewModelSuffix.Length] : typeName;
}
