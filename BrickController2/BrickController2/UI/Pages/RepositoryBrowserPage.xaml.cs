// Code-behind of the repository browser page.
using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.ViewModels;
using Microsoft.Maui.Controls.Xaml;

namespace BrickController2.UI.Pages
{
    /// <summary>
    /// Page that lists the creations and sequences stored in the repository.
    /// </summary>
    [XamlCompilation(XamlCompilationOptions.Compile)]
    public partial class RepositoryBrowserPage
    {
        /// <summary>
        /// Creates the page.
        /// </summary>
        /// <param name="vm">View model.</param>
        /// <param name="backgroundService">Background service of the page base.</param>
        /// <param name="dialogServerHost">Dialog host of the page base.</param>
        public RepositoryBrowserPage(PageViewModelBase vm, IBackgroundService backgroundService, IDialogServerHost dialogServerHost)
            : base(backgroundService, dialogServerHost)
        {
            InitializeComponent();
            AfterInitialize(vm);
        }
    }
}
