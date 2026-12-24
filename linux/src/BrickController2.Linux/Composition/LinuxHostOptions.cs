// LinuxHostOptions: the settings the composition root needs to wire the platform services.
namespace BrickController2.Linux.Composition;

/// <summary>
/// Which kernel/BlueZ mechanism is used to advertise manufacturer data.
/// </summary>
public enum AdvertiserKind
{
    /// <summary>
    /// Use the management API when its socket opens, otherwise BlueZ.
    /// </summary>
    Auto,

    /// <summary>
    /// Always use the BlueZ LEAdvertisingManager1 D-Bus API.
    /// </summary>
    BlueZ,

    /// <summary>
    /// Always use the kernel management socket.
    /// </summary>
    Mgmt,
}

/// <summary>
/// Options for <see cref="HostComposition"/>.
/// </summary>
public sealed class LinuxHostOptions
{
    /// <summary>
    /// Folder that holds the databases, preferences, settings and the token. Must be the effective
    /// <c>LocalApplicationData</c> folder, because the core derives its database paths from it.
    /// </summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>
    /// When true the simulated Bluetooth service is used instead of BlueZ.
    /// </summary>
    public bool Simulate { get; set; }

    /// <summary>
    /// Name of the Bluetooth adapter, for example "hci0".
    /// </summary>
    public string Adapter { get; set; } = "hci0";

    /// <summary>
    /// Advertising backend selection.
    /// </summary>
    public AdvertiserKind Advertiser { get; set; } = AdvertiserKind.Auto;
}
