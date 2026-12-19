using BrickController2.DeviceManagement;
using Microsoft.Maui.Controls.Xaml;

namespace BrickController2.UI.Controls.Devices;

/// <summary>
/// Channel selector view of the MKH4.0 module: four channel buttons whose letters come from the default MouldKing set.
/// </summary>
[XamlCompilation(XamlCompilationOptions.Compile)]
public partial class MKH4ChannelSelectorView : DeviceChannelSelectorViewBase, IDeviceChannelSelectorView
{
    /// <summary>
    /// Device type this view is registered for; the view factory uses it to pick the selector.
    /// </summary>
    public static DeviceType DeviceType => DeviceType.MKH4;
    /// <summary>
    /// Device type used by the base class to look up channel labels and icons.
    /// The buttons intentionally show MK4 icons (preserved from the original XAML).
    /// </summary>
    protected override DeviceType SelectorDeviceType => DeviceType.MKH4;

    /// <summary>
    /// Creates the view, loads the XAML and registers the four channel buttons (channels 0-3) with the base class.
    /// </summary>
    public MKH4ChannelSelectorView()
    {
        InitializeComponent();
        RegisterChannelButtons(MKH4Channel0, MKH4Channel1, MKH4Channel2, MKH4Channel3);
    }
}
