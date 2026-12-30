// Settings rows of the camera panel: the on / off switch and the entry to the camera list.
using System.Threading.Tasks;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.ViewModels;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// Group id (and translation key of the header) of the camera rows.
/// </summary>
internal static class CameraSettingsGroup
{
    public const string Id = "Camera";
    public const int FirstOrder = 200;
}

/// <summary>
/// Switch "Camera panel": off = no page gets a panel any more (open pages hide theirs), on = the root page is
/// recreated like after a language change so that every page opened from then on has it.
/// </summary>
public sealed class CameraPanelSettingsItem : ToggleSettingsItem
{
    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="store">Holds the switch.</param>
    /// <param name="panelSwitch">Writes the switch and applies a change.</param>
    public CameraPanelSettingsItem(ICameraSettingsStore store, CameraPanelSwitch panelSwitch)
        : base("CameraPanel", () => true, () => store.Enabled, panelSwitch.SetEnabled)
    {
    }

    /// <inheritdoc />
    public override string GroupId => CameraSettingsGroup.Id;

    /// <inheritdoc />
    public override int Order => CameraSettingsGroup.FirstOrder;
}

/// <summary>
/// Row "Cameras" with the number of enabled cameras; pressing it opens the camera list page.
/// </summary>
public sealed class CameraListSettingsItem : PickerSettingsItem
{
    private readonly INavigationService _navigation;

    /// <summary>
    /// Creates the row.
    /// </summary>
    public CameraListSettingsItem(INavigationService navigation, ICameraSettingsStore store)
        : base("Cameras", () => store.EnabledCameras.Count.ToString())
    {
        _navigation = navigation;
    }

    /// <inheritdoc />
    public override string GroupId => CameraSettingsGroup.Id;

    /// <inheritdoc />
    public override int Order => CameraSettingsGroup.FirstOrder + 10;

    /// <inheritdoc />
    public override void Attach()
    {
        // The list may have changed while the camera page was open.
        RaiseValueChanged();
    }

    /// <inheritdoc />
    protected override Task OnPressedAsync() => _navigation.NavigateToAsync<CameraSettingsPageViewModel>();
}
