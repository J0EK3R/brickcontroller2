// View model of the repository browser: lists the items stored in the external store and runs their actions.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.CreationManagement.Sync;
using BrickController2.UI.Commands;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;

namespace BrickController2.UI.ViewModels
{
    /// <summary>
    /// Shows the content of the repository (creations and sequences) with a state text per row. Tapping a row offers
    /// the actions the sync service describes (import, update, resolve, delete in the repository).
    /// </summary>
    public class RepositoryBrowserPageViewModel : PageViewModelBase
    {
        private readonly IItemSyncService _syncService;
        private readonly IDialogService _dialogService;

        private string _header = string.Empty;
        private bool _isEmpty;

        /// <summary>
        /// Creates the view model.
        /// </summary>
        /// <param name="navigationService">Navigation.</param>
        /// <param name="translationService">Translations of the core texts.</param>
        /// <param name="syncService">The sync service (the git module's implementation).</param>
        /// <param name="dialogService">Dialogs.</param>
        public RepositoryBrowserPageViewModel(
            INavigationService navigationService,
            ITranslationService translationService,
            IItemSyncService syncService,
            IDialogService dialogService)
            : base(navigationService, translationService)
        {
            _syncService = syncService;
            _dialogService = dialogService;
            RefreshCommand = new SafeCommand(LoadAsync);
            EntryTappedCommand = new SafeCommand<RepositoryEntry>(EntryTappedAsync);
        }

        /// <summary>
        /// Title of the page.
        /// </summary>
        public string PageTitle => _syncService.ActionTitle;

        /// <summary>
        /// Text of the refresh button.
        /// </summary>
        public string RefreshText => _syncService.RefreshTitle;

        /// <summary>
        /// Text shown when the repository is empty.
        /// </summary>
        public string EmptyText => _syncService.EmptyText;

        /// <summary>
        /// Repository, branch and time of the check.
        /// </summary>
        public string Header
        {
            get => _header;
            private set { _header = value; RaisePropertyChanged(); }
        }

        /// <summary>
        /// True when the repository holds no items.
        /// </summary>
        public bool IsEmpty
        {
            get => _isEmpty;
            private set { _isEmpty = value; RaisePropertyChanged(); }
        }

        /// <summary>
        /// Rows of the creations section.
        /// </summary>
        public ObservableCollection<RepositoryEntry> Creations { get; } = new();

        /// <summary>
        /// Rows of the sequences section.
        /// </summary>
        public ObservableCollection<RepositoryEntry> Sequences { get; } = new();

        /// <summary>
        /// Reads the repository again.
        /// </summary>
        public ICommand RefreshCommand { get; }

        /// <summary>
        /// A row was tapped.
        /// </summary>
        public ICommand EntryTappedCommand { get; }

        /// <inheritdoc />
        public override async void OnAppearing()
        {
            base.OnAppearing();
            try
            {
                await LoadAsync();
            }
            catch (OperationCanceledException)
            {
                // the page was left while loading
            }
        }

        private async Task LoadAsync()
        {
            RepositoryListing? listing = null;
            await _dialogService.ShowProgressDialogAsync(
                false,
                async (progressDialog, token) => listing = await _syncService.ListRepositoryAsync(token),
                Translate("Loading"),
                token: DisappearingToken);

            if (listing is null)
            {
                return;
            }

            Header = listing.Header;
            Replace(Creations, listing.Creations);
            Replace(Sequences, listing.Sequences);
            IsEmpty = Creations.Count == 0 && Sequences.Count == 0;
        }

        private async Task EntryTappedAsync(RepositoryEntry entry)
        {
            try
            {
                if (entry.Actions.Count == 0)
                {
                    return;
                }

                var choice = await _dialogService.ShowSelectionDialogAsync(entry.Actions, entry.Name, Translate("Cancel"), DisappearingToken);
                if (!choice.IsOk)
                {
                    return;
                }

                await _syncService.RunEntryActionAsync(entry, choice.SelectedItem, DisappearingToken);
                await LoadAsync();
            }
            catch (OperationCanceledException)
            {
                // the page was left
            }
        }

        private static void Replace(ObservableCollection<RepositoryEntry> target, IReadOnlyList<RepositoryEntry> source)
        {
            target.Clear();
            foreach (var entry in source)
            {
                target.Add(entry);
            }
        }
    }
}
