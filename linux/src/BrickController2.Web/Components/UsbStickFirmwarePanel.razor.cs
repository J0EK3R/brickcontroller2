// UsbStickFirmwarePanel (code): state and actions of the firmware panel of the settings group "USB stick".
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using BrickController2.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;

namespace BrickController2.Web.Components;

/// <summary>
/// The firmware section of Settings, USB stick. It never writes without the user pressing "Install now" on a chosen stick: the target is the MAC
/// address of the row, the confirmation block names it, and the flasher checks it again with esptool. Polling (the base class) keeps the list
/// and the job card current; the sticks are asked once when the page opens, on "Reload list" and when the set of plugged in sticks changes.
/// </summary>
public partial class UsbStickFirmwarePanel
{
    private const long MaxUploadBytes = StickImageValidator.MaxBytes;

    private StickStatusSnapshot _status = null!;
    private StickCandidateInfo? _pending;
    private StickImageOrigin _origin = StickImageOrigin.Bundled;
    private byte[]? _upload;
    private StickImageInfo? _uploadInfo;
    private string? _uploadName;
    private bool _overwrite;
    private bool _refreshing;
    private bool _checking;
    private string? _message;
    private bool _messageIsError;
    private string _knownSticks = string.Empty;

    [Inject] private LinuxStickService Stick { get; set; } = default!;

    [Inject] private StickFlasher Flasher { get; set; } = default!;

    /// <inheritdoc />
    protected override void OnInitialized()
    {
        _status = Stick.GetStatus();
        _knownSticks = KeyOf(_status);
        _ = RefreshAsync();
    }

    /// <inheritdoc />
    protected override void OnPoll()
    {
        _status = Stick.GetStatus();
        var key = KeyOf(_status);
        if (key != _knownSticks)
        {
            // a stick was plugged in or pulled: ask again (never while a job runs)
            _knownSticks = key;
            if (!Busy)
            {
                _ = RefreshAsync();
            }
        }
    }

    private static string KeyOf(StickStatusSnapshot status) => string.Join(',', status.Candidates.Select(c => c.Serial ?? c.Port));

    private StickFlashJob? Job => Flasher.GetJob();

    /// <summary>
    /// True while a flash job runs: every action that could disturb it is disabled.
    /// </summary>
    private bool Busy => Job is { State: StickFlashState.Queued or StickFlashState.Running };

    private string? Hint => UsbStickText.ChoiceHint(L, _status);

    private static bool IsBc2(StickCandidateInfo stick) =>
        stick.State is StickCandidateState.InUse or StickCandidateState.Bc2Firmware or StickCandidateState.Incompatible;

    /// <summary>
    /// The update this stick is offered: only when it runs a plain version and a newer one is available (never a downgrade).
    /// </summary>
    private (string Version, StickImageOrigin Origin)? UpdateOffered(StickCandidateInfo stick)
    {
        if (!IsBc2(stick))
        {
            return null;
        }

        var newest = Flasher.Catalog.NewestVersion(out var origin);
        return StickFirmwareCatalog.IsUpdate(stick.Firmware, newest) ? (newest!.ToString(), origin) : null;
    }

    private string VersionsText
    {
        get
        {
            var bundled = Flasher.Catalog.ReadBundled(out _);
            var parts = new System.Collections.Generic.List<string>();
            parts.Add(bundled is null ? L["No bundled image"] : L["Bundled version {0}", bundled.Version]);
            if (Flasher.Catalog.LastCheck is { } check)
            {
                parts.Add(UsbStickText.ReleaseCheck(L, check));
            }

            return string.Join(" - ", parts);
        }
    }

    private string BundledText => Flasher.Catalog.ReadBundled(out _) is { } bundled ? L["Bundled image {0}", bundled.Version] : L["No bundled image"];

    private bool ReleaseInstallable => Flasher.Catalog.LastCheck is { HasInstallableImage: true };

    private string ReleaseText => Flasher.Catalog.LastCheck is { HasInstallableImage: true } check
        ? L["Newest release {0}", check.Image!.Tag]
        : L["Newest release (use Check for updates first)"];

    private string UploadText => _uploadInfo is null
        ? string.Empty
        : _uploadInfo.IsBc2Image ? L["{0}: BC2 stick image {1}", _uploadName ?? "?", _uploadInfo.BuildVersion ?? "?"] : L["{0}: not a BC2 stick image", _uploadName ?? "?"];

    /// <summary>
    /// The version the chosen image would install, when it is known.
    /// </summary>
    private Version? ChosenVersion => _origin switch
    {
        StickImageOrigin.Bundled => Flasher.Catalog.ReadBundled(out _)?.ParsedVersion,
        StickImageOrigin.Release => Flasher.Catalog.LastCheck?.Image?.ParsedVersion,
        _ => _uploadInfo?.ReleaseVersion,
    };

    private bool IsDowngrade
    {
        get
        {
            var installed = StickVersions.TryParse(_pending?.Firmware);
            return installed is not null && ChosenVersion is { } chosen && chosen < installed;
        }
    }

    /// <summary>
    /// A stick that does not run BC2 firmware, or an image that is not a BC2 image, needs the explicit yes.
    /// </summary>
    private bool NeedsConfirmation => (_pending is not null && !IsBc2(_pending)) || (_origin == StickImageOrigin.File && _uploadInfo is { IsBc2Image: false });

    private string OverwriteText => _pending is not null && !IsBc2(_pending)
        ? L["This stick does not run BC2 firmware. I confirm that its current firmware may be overwritten."]
        : L["The image is not a BC2 stick image. I confirm that it may be written."];

    private bool CanStart => !Busy && _pending is not null && (!NeedsConfirmation || _overwrite) && (_origin != StickImageOrigin.File || _upload is not null);

    private void Select(StickCandidateInfo stick, StickImageOrigin origin)
    {
        _pending = stick;
        _origin = origin;
        _overwrite = false;
        _message = null;
    }

    private void SetOrigin(StickImageOrigin origin) => _origin = origin;

    private void CancelPending() => _pending = null;

    private async Task OnUploadAsync(InputFileChangeEventArgs e)
    {
        _upload = null;
        _uploadInfo = null;
        try
        {
            using var stream = e.File.OpenReadStream(MaxUploadBytes);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            _upload = buffer.ToArray();
            _uploadName = e.File.Name;
            _uploadInfo = StickImageValidator.Inspect(_upload, null);
        }
        catch (StickToolException ex)
        {
            _upload = null;
            Report(UsbStickText.Error(L, ex.Code, ex.Message), isError: true);
        }
        catch (IOException)
        {
            Report(UsbStickText.Error(L, "invalid_image", string.Empty), isError: true);
        }
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || Busy)
        {
            return;
        }

        _refreshing = true;
        try
        {
            await Stick.RefreshSticksAsync();
        }
        finally
        {
            _refreshing = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task CheckAsync()
    {
        _checking = true;
        try
        {
            await Flasher.Catalog.CheckReleaseAsync();
        }
        finally
        {
            _checking = false;
        }
    }

    private async Task ChooseAsync(string? mac)
    {
        try
        {
            await Stick.SetPreferredAsync(mac);
            Report(mac is null ? L["The choice was cleared."] : L["BC2 now advertises through the stick {0}.", mac], isError: false);
        }
        catch (StickToolException ex)
        {
            Report(UsbStickText.Error(L, ex.Code, ex.Message), isError: true);
        }
    }

    private async Task StartAsync()
    {
        if (_pending?.Mac is not { } mac)
        {
            return;
        }

        try
        {
            var request = new StickFlashRequest(null, null, _origin == StickImageOrigin.File ? _upload : null, Target: mac, OverwriteUnknown: _overwrite, Origin: _origin);
            await Flasher.StartAsync(request);
            _pending = null;
            _message = null;
        }
        catch (StickToolException ex)
        {
            Report(UsbStickText.Error(L, ex.Code, ex.Message), isError: true);
        }
    }

    private void Report(string text, bool isError)
    {
        _message = text;
        _messageIsError = isError;
    }
}
