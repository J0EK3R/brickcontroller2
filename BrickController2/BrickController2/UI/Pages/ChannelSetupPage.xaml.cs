using BrickController2.UI.Services.Background;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.ViewModels;

namespace BrickController2.UI.Pages
{
    public partial class ChannelSetupPage
    {
        public ChannelSetupPage(PageViewModelBase vm, IBackgroundService backgroundService, IDialogServerHost dialogServerHost)
            : base(backgroundService, dialogServerHost)
        {
            InitializeComponent();
            AfterInitialize(vm);
        }

        /// <summary>
        /// The user finished the input in the max servo angle number field (Enter or focus lost):
        /// the view model applies the typed text.
        /// </summary>
        private void OnMaxServoAngleEntryFinished(object? sender, System.EventArgs e)
            => (BindingContext as ChannelSetupPageViewModel)?.CommitMaxServoAngleText();
    }
}