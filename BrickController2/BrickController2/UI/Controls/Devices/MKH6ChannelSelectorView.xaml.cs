using BrickController2.DeviceManagement;
using Microsoft.Maui.Controls.Xaml;

namespace BrickController2.UI.Controls.Devices;

/// <summary>
/// Channel selector view of the MKH6.0 hub: six channel buttons (A to F) whose letters come from the default MouldKing set.
/// </summary>
[XamlCompilation(XamlCompilationOptions.Compile)]
public partial class MKH6ChannelSelectorView : DeviceChannelSelectorViewBase, IDeviceChannelSelectorView
{
    /// <summary>
    /// Device type this view is registered for; the view factory uses it to pick the selector.
    /// </summary>
    public static DeviceType DeviceType => DeviceType.MKH6;

    /// <summary>
    /// Device type used by the base class to look up channel labels and icons.
    /// </summary>
    protected override DeviceType SelectorDeviceType => DeviceType.MKH6;

    /// <summary>
    /// Creates the view, loads the XAML and registers the six channel buttons (channels 0-5) with the base class.
    /// </summary>
    public MKH6ChannelSelectorView()
    {
        InitializeComponent();
        RegisterChannelButtons(MKH6Channel0, MKH6Channel1, MKH6Channel2, MKH6Channel3, MKH6Channel4, MKH6Channel5);
    }
}
