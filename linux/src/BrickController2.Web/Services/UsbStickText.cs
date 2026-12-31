// UsbStickText: the one-line description of the USB advertiser stick for the settings row and the status page.
using BrickController2.Linux.UsbStick;
using Microsoft.Extensions.Localization;
using BrickController2.Web.Resources;

namespace BrickController2.Web.Services;

/// <summary>
/// Turns a <see cref="StickStatusSnapshot"/> into a sentence in the language of the caller (the culture of the request).
/// </summary>
public static class UsbStickText
{
    /// <summary>
    /// The status line, for example "USB stick connected: firmware 0.2.2 on /dev/ttyACM1 (3 of 16 sets in use)".
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="status">What the stick service reports.</param>
    public static string Describe(IStringLocalizer<Strings> L, StickStatusSnapshot status)
    {
        if (status.Mode == LinuxUsbAdvertiserMode.Off)
        {
            return L["Not used: the kernel advertiser is used"];
        }

        var required = status.Mode == LinuxUsbAdvertiserMode.Only;
        return status.State switch
        {
            "connected" => L["Stick connected: firmware {0} on {1} ({2} of {3} sets in use)",
                status.Firmware ?? "?", status.Port ?? "?", status.Sets.Count, UsableSets(status.Capabilities)],
            "lost" => L["Stick connection lost, trying to reconnect"],
            "incompatible" => L["The stick speaks an incompatible protocol version"],
            _ => required ? L["Stick required but not found"] : L["No stick found (using the kernel advertiser)"],
        };
    }

    // Sets the host may use (virtual sets of a 1.3 stick); capabilities built without the field fall back to the plain set count.
    private static int UsableSets(StickCapabilities? capabilities) =>
        capabilities is null ? 0 : capabilities.UsableSets > 0 ? capabilities.UsableSets : capabilities.MaxSets;

    /// <summary>
    /// Name of a mode for the value of the settings row.
    /// </summary>
    /// <param name="L">UI texts.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="off">The translated word for "off" of the core texts.</param>
    public static string ModeName(IStringLocalizer<Strings> L, LinuxUsbAdvertiserMode mode, string off) => mode switch
    {
        LinuxUsbAdvertiserMode.Auto => L["Automatic: stick if present"],
        LinuxUsbAdvertiserMode.Only => L["Stick only"],
        _ => off,
    };
}
