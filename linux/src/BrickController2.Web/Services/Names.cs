// Names: display texts for core enums.
using BrickController2.DeviceManagement;

namespace BrickController2.Web.Services;

/// <summary>
/// Readable names of core values for the pages.
/// </summary>
public static class Names
{
    /// <summary>
    /// Display name of a device type (the enum name with spaces).
    /// </summary>
    /// <param name="type">The device type.</param>
    public static string Of(DeviceType type) => type.ToString().Replace('_', ' ');
}
