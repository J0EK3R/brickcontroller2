// The singletons a panel view needs, bundled so a page can get them with one lookup.
using BrickController2.CameraView.Settings;
using BrickController2.CameraView.Streaming;
using BrickController2.UI.Services.Translation;

namespace BrickController2.CameraView.UI;

/// <summary>
/// Services shared by all panel views of all pages.
/// </summary>
/// <param name="Store">Persistent panel state and camera list.</param>
/// <param name="Hub">The running streams.</param>
/// <param name="Surfaces">Creates the drawing view of a stream.</param>
/// <param name="Translation">Texts of the panel.</param>
public sealed record CameraPanelServices(
    ICameraSettingsStore Store,
    CameraStreamHub Hub,
    ICameraSurfaceFactory Surfaces,
    ITranslationService Translation);
