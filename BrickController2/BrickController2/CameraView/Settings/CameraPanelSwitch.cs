// Applies a change of the "camera panel" setting.
using System;
using System.Threading.Tasks;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;
using Microsoft.Maui;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// With the panel off a page is not wrapped at all (its visual tree stays as upstream made it). Switching it off needs
/// nothing more (pages that are open hide their panel, new pages are not wrapped); switching it on recreates the root
/// page, exactly like a language change does, so that every page opened afterwards has the panel. The streams are not
/// affected (they only run while a panel is open) and the navigation returns to the root page.
/// </summary>
public sealed class CameraPanelSwitch
{
    private const int ProgressDialogDelayMs = 500;

    private readonly ICameraSettingsStore _store;
    private readonly IDialogService _dialogService;
    private readonly INavigationService _navigationService;
    private readonly ITranslationService _translationService;
    private readonly IApplication _application;

    /// <summary>
    /// Creates the switch.
    /// </summary>
    public CameraPanelSwitch(
        ICameraSettingsStore store,
        IDialogService dialogService,
        INavigationService navigationService,
        ITranslationService translationService,
        IApplication application)
    {
        _store = store;
        _dialogService = dialogService;
        _navigationService = navigationService;
        _translationService = translationService;
        _application = application;
    }

    /// <summary>
    /// Stores the new value; when it turns the panel on, the pages are rebuilt.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        _store.Enabled = enabled;
        if (enabled)
        {
            _ = ReloadAsync();
        }
    }

    /// <summary>
    /// Recreates the root page behind a progress dialog and goes back from the settings page.
    /// </summary>
    private async Task ReloadAsync()
    {
        try
        {
            await _dialogService.ShowProgressDialogAsync(
                false,
                (progressDialog, token) =>
                {
                    (_application as App)?.ReloadRootPage();
                    return Task.Delay(ProgressDialogDelayMs, token);
                },
                _translationService.Translate("Applying"));
            await _navigationService.NavigateBackAsync();
        }
        catch (Exception ex)
        {
            // Only the type; the switch itself is stored, the panel shows on the next start at the latest.
            Console.WriteLine("Camera panel reload failed: " + ex.GetType().Name);
        }
    }
}
