// One camera of the user's list: a display name and the MJPEG URL of its stream.
using System;

namespace BrickController2.CameraView.Settings;

/// <summary>
/// A camera the panel can show.
/// </summary>
/// <param name="Id">Stable identifier (survives renaming); selections refer to it.</param>
/// <param name="Name">Name shown in the panel and in the settings.</param>
/// <param name="Url">Full http(s) URL of the MJPEG stream.</param>
public sealed record CameraEntry(string Id, string Name, string Url)
{
    /// <summary>
    /// False hides the camera from the panel and stops its stream; name, address and selections are kept.
    /// Entries stored before this flag existed have no such property and read as enabled.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Creates an entry with a new identifier.
    /// </summary>
    public static CameraEntry Create(string name, string url) => new(Guid.NewGuid().ToString("N"), name.Trim(), url.Trim());

    /// <summary>
    /// True when the URL is an absolute http or https address (the only kinds the stream reader supports).
    /// </summary>
    public static bool IsValidUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);
}
