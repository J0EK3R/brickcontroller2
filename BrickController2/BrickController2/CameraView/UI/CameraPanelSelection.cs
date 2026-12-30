// Pure decision which cameras the panel shows: the chosen ids restricted to enabled cameras.
using System.Collections.Generic;
using System.Linq;
using BrickController2.CameraView.Settings;

namespace BrickController2.CameraView.UI;

/// <summary>
/// Result of <see cref="CameraPanelSelection.Resolve"/>.
/// </summary>
/// <param name="Chosen">Ids of the chosen cameras that are enabled (chips shown as "on").</param>
/// <param name="Wanted">The cameras to show and stream, in selection order.</param>
public sealed record CameraPanelSelectionResult(IReadOnlyList<string> Chosen, IReadOnlyList<CameraEntry> Wanted);

/// <summary>
/// Combines the enabled cameras with the stored selection. A selected id of a disabled or deleted camera is
/// ignored here (never an error); the stored selection itself is not changed, so enabling the camera again
/// brings it back.
/// </summary>
public static class CameraPanelSelection
{
    /// <summary>
    /// Restricts <paramref name="selectedIds"/> to the cameras in <paramref name="enabledCameras"/>.
    /// </summary>
    public static CameraPanelSelectionResult Resolve(IReadOnlyList<CameraEntry> enabledCameras, IEnumerable<string> selectedIds)
    {
        var byId = enabledCameras.ToDictionary(c => c.Id);
        var wanted = selectedIds.Where(byId.ContainsKey).Distinct().Select(id => byId[id]).ToList();
        return new CameraPanelSelectionResult(wanted.Select(c => c.Id).ToList(), wanted);
    }
}
