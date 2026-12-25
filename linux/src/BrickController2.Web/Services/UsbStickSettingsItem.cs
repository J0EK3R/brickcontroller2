// UsbStickSettingsItem: settings row "USB advertiser" (Off / Auto / Only) with the status of the stick.
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.UI.Commands;
using BrickController2.Linux.UsbStick;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using BrickController2.Web.Resources;
using Microsoft.Extensions.Localization;

namespace BrickController2.Web.Services;

/// <summary>
/// The row of the settings page that switches the USB advertiser stick. Its group is the core group id "UsbStick" and its title the
/// core key "UsbAdvertiser", so both are translated by the core texts (USB stick / USB-Stick). The value is the chosen mode, the status
/// line says whether a stick was found. The mode applies to devices that are created afterwards (documented in docs/usb-stick.md).
/// </summary>
public sealed class UsbStickSettingsItem : ISettingsItem
{
    private readonly LinuxStickService _service;
    private readonly IDialogService _dialogs;
    private readonly ITranslationService _core;
    private readonly IStringLocalizer<Strings> _texts;
    private CancellationTokenSource? _page;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="service">The stick service of the host.</param>
    /// <param name="dialogs">Shows the selection of the mode.</param>
    /// <param name="core">Translates the core texts.</param>
    /// <param name="texts">The texts of the web UI.</param>
    public UsbStickSettingsItem(LinuxStickService service, IDialogService dialogs, ITranslationService core, IStringLocalizer<Strings> texts)
    {
        _service = service;
        _dialogs = dialogs;
        _core = core;
        _texts = texts;
        Command = new SafeCommand(OnPressedAsync);
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public string TitleKey => "UsbAdvertiser";

    /// <inheritdoc />
    public ICommand Command { get; }

    /// <inheritdoc />
    public string GroupId => "UsbStick";

    /// <inheritdoc />
    public int Order => 100;

    /// <inheritdoc />
    public string Value => UsbStickText.ModeName(_texts, _service.Mode, _core.Translate("Off"));

    /// <inheritdoc />
    public string Status => UsbStickText.Describe(_texts, _service.GetStatus());

    /// <inheritdoc />
    public void Attach()
    {
        _page?.Cancel();
        _page = new CancellationTokenSource();
        _service.Changed += OnChanged;
    }

    /// <inheritdoc />
    public void Detach()
    {
        _service.Changed -= OnChanged;
        _page?.Cancel();
        _page = null;
    }

    /// <inheritdoc />
    private async Task OnPressedAsync()
    {
        var modes = Enum.GetValues<LinuxUsbAdvertiserMode>();
        var names = modes.Select(m => UsbStickText.ModeName(_texts, m, _core.Translate("Off"))).ToArray();
        var result = await _dialogs.ShowSelectionDialogAsync(names, _core.Translate("UsbAdvertiser"), _core.Translate("Cancel"), _page?.Token ?? default);
        if (result.IsOk && Array.IndexOf(names, result.SelectedItem) is var index and >= 0)
        {
            _service.Mode = modes[index];
            Raise();
        }
    }

    /// <summary>
    /// The stick state or the mode changed (any thread): the row asks for a redraw.
    /// </summary>
    private void OnChanged(object? sender, EventArgs e) => Raise();

    private void Raise()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
    }
}
