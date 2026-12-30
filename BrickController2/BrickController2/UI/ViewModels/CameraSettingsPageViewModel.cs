// View model of the camera list page: add, edit, delete, test and import cameras for the camera panel.
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.CameraView.Settings;
using BrickController2.CreationManagement;
using BrickController2.UI.Commands;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;

namespace BrickController2.UI.ViewModels;

/// <summary>
/// One row of the camera list.
/// </summary>
/// <param name="Entry">The stored camera.</param>
public sealed record CameraListItem(CameraEntry Entry)
{
    /// <summary>
    /// Name shown in the list and in the panel.
    /// </summary>
    public string Name => Entry.Name;

    /// <summary>
    /// Address of the stream.
    /// </summary>
    public string Url => Entry.Url;

    /// <summary>
    /// True when the camera is offered in the camera panel.
    /// </summary>
    public bool Enabled => Entry.Enabled;

    /// <summary>
    /// Opacity of the row texts: disabled cameras are dimmed.
    /// </summary>
    public double RowOpacity => Entry.Enabled ? 1.0 : 0.5;
}

/// <summary>
/// Lists the configured cameras and edits them. Addresses are typed by the user or built from go2rtc stream names;
/// the import never keeps anything but the names (see <see cref="Go2RtcImporter"/>).
/// </summary>
public class CameraSettingsPageViewModel : PageViewModelBase
{
    private readonly ICameraSettingsStore _store;
    private readonly IDialogService _dialogs;
    private readonly Go2RtcImporter _importer;
    private readonly CameraConnectionTester _tester;
    private readonly ICreationManager _creations;

    /// <summary>
    /// Creates the view model.
    /// </summary>
    public CameraSettingsPageViewModel(
        INavigationService navigationService,
        ITranslationService translationService,
        ICameraSettingsStore store,
        IDialogService dialogs,
        Go2RtcImporter importer,
        CameraConnectionTester tester,
        ICreationManager creations)
        : base(navigationService, translationService)
    {
        _store = store;
        _dialogs = dialogs;
        _importer = importer;
        _tester = tester;
        _creations = creations;

        AddCommand = new SafeCommand(AddAsync);
        ImportCommand = new SafeCommand(ImportAsync);
        EditCommand = new SafeCommand<CameraListItem>(EditAsync);
        RenameCommand = new SafeCommand<CameraListItem>(RenameAsync);
        ToggleEnabledCommand = new SafeCommand<CameraListItem>(ToggleEnabled);
        DeleteCommand = new SafeCommand<CameraListItem>(DeleteAsync);
        TestCommand = new SafeCommand<CameraListItem>(TestAsync);
        Reload();
    }

    /// <summary>
    /// The cameras in list order.
    /// </summary>
    public ObservableCollection<CameraListItem> Cameras { get; } = [];

    /// <summary>
    /// Add a camera by typing name and address.
    /// </summary>
    public ICommand AddCommand { get; }

    /// <summary>
    /// Import stream names from a go2rtc server.
    /// </summary>
    public ICommand ImportCommand { get; }

    /// <summary>
    /// Change name and address of a camera.
    /// </summary>
    public ICommand EditCommand { get; }

    /// <summary>
    /// Change only the name of a camera.
    /// </summary>
    public ICommand RenameCommand { get; }

    /// <summary>
    /// Show or hide a camera in the camera panel (tap on its checkbox).
    /// </summary>
    public ICommand ToggleEnabledCommand { get; }

    /// <summary>
    /// Remove a camera.
    /// </summary>
    public ICommand DeleteCommand { get; }

    /// <summary>
    /// Try to receive pictures from a camera.
    /// </summary>
    public ICommand TestCommand { get; }

    /// <inheritdoc />
    public override void OnAppearing()
    {
        base.OnAppearing();
        // Selections of deleted creations are dropped here; an empty list means "not loaded yet", then nothing is dropped.
        var ids = _creations.Creations.Select(c => c.Id).ToList();
        if (ids.Count > 0)
        {
            _store.PruneSelections(ids);
        }
    }

    private void Reload()
    {
        Cameras.Clear();
        foreach (var camera in _store.Cameras)
        {
            Cameras.Add(new CameraListItem(camera));
        }
    }

    private void Save(System.Collections.Generic.IEnumerable<CameraEntry> cameras)
    {
        _store.SaveCameras(cameras);
        Reload();
    }

    private async Task AddAsync()
    {
        var entry = await AskCameraAsync(string.Empty, string.Empty);
        if (entry is not null)
        {
            Save(_store.Cameras.Append(entry));
        }
    }

    private async Task EditAsync(CameraListItem item)
    {
        var entry = await AskCameraAsync(item.Name, item.Url, item.Entry.Id);
        if (entry is not null)
        {
            // "with" on the stored entry keeps the enabled state; the dialog only changes name and address.
            Save(_store.Cameras.Select(c => c.Id == entry.Id ? c with { Name = entry.Name, Url = entry.Url } : c));
        }
    }

    private async Task RenameAsync(CameraListItem item)
    {
        var result = await _dialogs.ShowInputDialogAsync(
            item.Name, Translate("CameraName"), Translate("Ok"), Translate("Cancel"), KeyboardType.Text, value => !string.IsNullOrWhiteSpace(value), DisappearingToken);
        if (!result.IsOk)
        {
            return;
        }

        // Id, address, enabled state and (id based) selections stay as they are.
        Save(_store.Cameras.Select(c => c.Id == item.Entry.Id ? c with { Name = result.Result.Trim() } : c));
    }

    private void ToggleEnabled(CameraListItem item)
    {
        // The row is rebuilt by Save, so the checkbox (read only, it only shows the state) picks up the new value.
        Save(_store.Cameras.Select(c => c.Id == item.Entry.Id ? c with { Enabled = !c.Enabled } : c));
    }

    private async Task DeleteAsync(CameraListItem item)
    {
        if (await _dialogs.ShowQuestionDialogAsync(Translate("Confirm"), Translate("CameraDeleteQuestion", item.Name), Translate("Yes"), Translate("No"), DisappearingToken))
        {
            Save(_store.Cameras.Where(c => c.Id != item.Entry.Id));
        }
    }

    /// <summary>
    /// Asks for name and address; null when cancelled. Keeps the id when editing.
    /// </summary>
    private async Task<CameraEntry?> AskCameraAsync(string name, string url, string? id = null)
    {
        var nameResult = await _dialogs.ShowInputDialogAsync(
            name, Translate("CameraName"), Translate("Ok"), Translate("Cancel"), KeyboardType.Text, value => !string.IsNullOrWhiteSpace(value), DisappearingToken);
        if (!nameResult.IsOk)
        {
            return null;
        }

        var urlResult = await _dialogs.ShowInputDialogAsync(
            url, Translate("CameraUrl"), Translate("Ok"), Translate("Cancel"), KeyboardType.Text, CameraEntry.IsValidUrl, DisappearingToken);
        if (!urlResult.IsOk)
        {
            return null;
        }

        return id is null ? CameraEntry.Create(nameResult.Result, urlResult.Result) : new CameraEntry(id, nameResult.Result.Trim(), urlResult.Result.Trim());
    }

    private async Task TestAsync(CameraListItem item)
    {
        CameraTestResult? result = null;
        var dialog = await _dialogs.ShowProgressDialogAsync(
            false,
            async (_, token) => result = await _tester.TestAsync(new Uri(item.Url), CameraConnectionTester.DefaultDuration, token).ConfigureAwait(false),
            Translate("CameraTest"),
            item.Name,
            Translate("Cancel"),
            DisappearingToken);
        if (dialog.IsCancelled || result is null)
        {
            return;
        }

        var text = result.Success
            ? Translate("CameraTestOk", result.Frames.ToString())
            : Translate("CameraTestFailed") + (result.Error.Length > 0 ? " (" + result.Error + ")" : string.Empty);
        await _dialogs.ShowMessageBoxAsync(item.Name, text, Translate("Ok"), DisappearingToken);
    }

    /// <summary>
    /// Asks for the go2rtc address, loads the stream names and lets the user pick the ones to add.
    /// </summary>
    private async Task ImportAsync()
    {
        var typed = await _dialogs.ShowInputDialogAsync(
            _store.LastImportBaseUrl, Translate("Go2RtcAddress"), Translate("Ok"), Translate("Cancel"), KeyboardType.Text,
            value => Go2RtcImporter.TryParseBase(value, out _), DisappearingToken);
        if (!typed.IsOk || !Go2RtcImporter.TryParseBase(typed.Result, out var baseUri))
        {
            return;
        }

        _store.LastImportBaseUrl = typed.Result.Trim();
        Go2RtcImportResult? result = null;
        var progress = await _dialogs.ShowProgressDialogAsync(
            false,
            async (_, token) => result = await _importer.LoadStreamNamesAsync(baseUri, token).ConfigureAwait(false),
            Translate("Go2RtcImport"),
            null,
            Translate("Cancel"),
            DisappearingToken);
        if (progress.IsCancelled || result is null)
        {
            return;
        }

        if (result.Error != Go2RtcImportError.None)
        {
            await _dialogs.ShowMessageBoxAsync(Translate("Error"), ErrorText(result), Translate("Ok"), DisappearingToken);
            return;
        }

        await PickStreamsAsync(baseUri, result.Names);
    }

    private string ErrorText(Go2RtcImportResult result) => result.Error switch
    {
        Go2RtcImportError.HttpError => Translate("Go2RtcHttpError", result.HttpStatus?.ToString() ?? string.Empty),
        Go2RtcImportError.BadResponse => Translate("Go2RtcBadResponse"),
        _ => Translate("Go2RtcUnreachable"),
    };

    /// <summary>
    /// Offers the streams that are not in the list yet, one pick at a time ("all" adds the rest), until nothing is left or the user stops.
    /// </summary>
    private async Task PickStreamsAsync(Uri baseUri, System.Collections.Generic.IReadOnlyList<string> names)
    {
        while (true)
        {
            var open = Go2RtcImporter.NewStreamNames(baseUri, names, _store.Cameras);
            if (open.Count == 0)
            {
                await _dialogs.ShowMessageBoxAsync(Translate("Go2RtcImport"), Translate("Go2RtcNothingNew"), Translate("Ok"), DisappearingToken);
                return;
            }

            var all = Translate("Go2RtcAll", open.Count.ToString());
            var pick = await _dialogs.ShowSelectionDialogAsync(open.Prepend(all).ToList(), Translate("Go2RtcPick"), Translate("Cancel"), DisappearingToken);
            if (!pick.IsOk)
            {
                return;
            }

            var chosen = pick.SelectedItem == all ? open : [pick.SelectedItem];
            Save(_store.Cameras.Concat(chosen.Select(n => CameraEntry.Create(n, Go2RtcImporter.BuildStreamUrl(baseUri, n)))));
            if (chosen.Count == open.Count)
            {
                return;
            }
        }
    }
}
