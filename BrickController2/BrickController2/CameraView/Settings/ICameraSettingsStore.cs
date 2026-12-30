// Persistence contract of the camera panel: on/off, open state, size, camera list and selections.
using System;
using System.Collections.Generic;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// Stores everything the camera panel remembers. Nothing of it is part of a creation or its export:
/// selections are kept per creation id in the app preferences, outside the creation database.
/// </summary>
public interface ICameraSettingsStore
{
    /// <summary>
    /// Raised after any value changed (also from another page's view).
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// False hides the panel completely (default true).
    /// </summary>
    bool Enabled { get; set; }

    /// <summary>
    /// True while the panel is pulled out (default false).
    /// </summary>
    bool PanelOpen { get; set; }

    /// <summary>
    /// Share of the page the open panel takes (width in landscape, height in portrait), default 0.4.
    /// </summary>
    float PanelSize { get; set; }

    /// <summary>
    /// The configured cameras in list order.
    /// </summary>
    IReadOnlyList<CameraEntry> Cameras { get; }

    /// <summary>
    /// The cameras the panel offers: <see cref="Cameras"/> without the disabled ones.
    /// </summary>
    IReadOnlyList<CameraEntry> EnabledCameras { get; }

    /// <summary>
    /// Replaces the camera list.
    /// </summary>
    void SaveCameras(IEnumerable<CameraEntry> cameras);

    /// <summary>
    /// Ids of the cameras shown for a creation; a creation without an own choice (and every page that is no
    /// player page: <c>null</c>) uses the last global choice. Ids of deleted cameras are dropped.
    /// </summary>
    IReadOnlyList<string> GetSelection(int? creationId);

    /// <summary>
    /// Remembers the cameras shown for a creation (<c>null</c>: the global choice).
    /// </summary>
    void SetSelection(int? creationId, IEnumerable<string> cameraIds);

    /// <summary>
    /// Forgets the selections of creations that do not exist any more.
    /// </summary>
    void PruneSelections(IEnumerable<int> existingCreationIds);

    /// <summary>
    /// The base URL typed at the last go2rtc import (convenience only, never a response of the server).
    /// </summary>
    string LastImportBaseUrl { get; set; }
}
