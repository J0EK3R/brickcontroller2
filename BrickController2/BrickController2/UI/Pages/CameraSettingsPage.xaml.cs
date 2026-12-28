// Code behind of the camera list page.
using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.ViewModels;
using Microsoft.Maui.Controls.Xaml;

namespace BrickController2.UI.Pages;

/// <summary>
/// The list of cameras of the camera panel (add, edit, delete, test, import).
/// </summary>
[XamlCompilation(XamlCompilationOptions.Compile)]
public partial class CameraSettingsPage
{
    /// <summary>
    /// Creates the page.
    /// </summary>
    public CameraSettingsPage(PageViewModelBase vm, IBackgroundService backgroundService, IDialogServerHost dialogServerHost)
        : base(backgroundService, dialogServerHost)
    {
        InitializeComponent();
        AfterInitialize(vm);
    }
}
