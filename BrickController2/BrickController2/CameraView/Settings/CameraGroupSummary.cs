// One-line summary of the "Camera" group on the settings page, shown below the header while the group is collapsed.
using System;
using System.ComponentModel;
using System.Globalization;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// Summary of the camera group: "off" while the camera panel is switched off, otherwise "on" and the number of
/// configured cameras (e.g. "on · 2 cameras"). Registered in Autofac as <see cref="ISettingsGroupSummary"/>.
/// </summary>
public sealed class CameraGroupSummary : ISettingsGroupSummary
{
    /// <summary>
    /// Separates the parts of the summary.
    /// </summary>
    public const string Separator = " \u00B7 ";

    private readonly ICameraSettingsStore _store;
    private readonly ITranslationService _translation;

    /// <summary>
    /// Creates the summary.
    /// </summary>
    /// <param name="store">Holds the panel switch and the camera list; raises <see cref="ICameraSettingsStore.Changed"/>.</param>
    /// <param name="translation">Translates the summary words.</param>
    public CameraGroupSummary(ICameraSettingsStore store, ITranslationService translation)
    {
        _store = store;
        _translation = translation;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public string GroupId => CameraSettingsGroup.Id;

    /// <inheritdoc />
    public string Summary
    {
        get
        {
            if (!_store.Enabled)
            {
                return _translation.Translate("CameraSummaryOff");
            }

            return _translation.Translate("CameraSummaryOn") + Separator + CountText(_store.EnabledCameras.Count);
        }
    }

    /// <inheritdoc />
    public void Attach() => _store.Changed += OnChanged;

    /// <inheritdoc />
    public void Detach() => _store.Changed -= OnChanged;

    // "no cameras" / "1 camera" / "n cameras", each with its own translation (the plural forms differ between languages).
    private string CountText(int count) => count switch
    {
        0 => _translation.Translate("CameraSummaryNoCameras"),
        1 => _translation.Translate("CameraSummaryOneCamera"),
        _ => string.Format(CultureInfo.CurrentCulture, _translation.Translate("CameraSummaryCameras"), count),
    };

    private void OnChanged(object? sender, EventArgs e)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
}
