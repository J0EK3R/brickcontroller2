// DeviceImages: finds the pictures of the device types (embedded in the core assembly) and opens them for the web UI.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using BrickController2.DeviceManagement;
using BrickController2.UI.Images;

namespace BrickController2.Web.Services;

/// <summary>
/// The core ships one picture per device type as an embedded resource (<c>UI/Images/*.png</c>) and a registry that knows the
/// names. The host serves them under <c>/device-images/&lt;name&gt;</c>, so the web pages can show them without copying
/// upstream files into the web project.
/// </summary>
public sealed class DeviceImages
{
    /// <summary>
    /// URL prefix of the image endpoint.
    /// </summary>
    public const string UrlPrefix = "/device-images/";

    private static readonly Assembly CoreAssembly = typeof(IDeviceImageRegistry).Assembly;
    private static readonly Regex SafeName = new("^[a-z0-9_]+\\.png$", RegexOptions.Compiled);

    private readonly IDeviceImageRegistry _registry;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="registry">The core registry of image names.</param>
    public DeviceImages(IDeviceImageRegistry registry)
    {
        _registry = registry;
    }

    /// <summary>
    /// URL of the picture of a device type, or null when the type has none.
    /// </summary>
    /// <param name="type">The device type.</param>
    /// <param name="small">True for the small variant (lists), false for the big one (device page).</param>
    public string? UrlFor(DeviceType type, bool small)
    {
        var info = _registry.GetImages(type);
        var name = small ? info.SmallImageResourceName : info.ImageResourceName;
        // fall back to the other size when only one exists
        if (!Exists(name))
        {
            name = small ? info.ImageResourceName : info.SmallImageResourceName;
        }

        return Exists(name) ? UrlPrefix + name : null;
    }

    /// <summary>
    /// Opens an embedded picture by file name (only plain <c>[a-z0-9_].png</c> names are accepted).
    /// </summary>
    /// <param name="name">File name, for example <c>sbrick_image.png</c>.</param>
    /// <returns>The stream, or null when the name is invalid or unknown.</returns>
    public static Stream? Open(string name)
        => SafeName.IsMatch(name) ? CoreAssembly.GetManifestResourceStream($"{ResourcePrefix}{name}") : null;

    private static string ResourcePrefix => "BrickController2.UI.Images.";

    private static bool Exists(string name) => SafeName.IsMatch(name) && CoreAssembly.GetManifestResourceNames().Contains(ResourcePrefix + name);
}
