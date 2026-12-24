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

    /// <summary>
    /// True: advertising devices share the hardware advertising sets through the advertising shaper. False (default):
    /// every advertising device gets an advertising instance of its own, the kernel rotates them.
    /// </summary>
    public bool AdvertisingShaper { get; set; }

    /// <summary>
    /// Number of hardware advertising sets the shaper may use (default 1: what a legacy controller such as the CYW43455 of a
    /// Raspberry Pi has). There is no management command that reports the hardware sets of a legacy controller, so it is a setting.
    /// </summary>
    public int AdvertisingSets { get; set; } = 1;

    /// <summary>
    /// Time in milliseconds the shaper keeps one telegram on a set before it hands the set to the next stream (20..1000).
    /// Default 40: on a legacy controller every data update restarts the advertising and sends at once, so a short dwell
    /// gives each of several devices many more telegrams per second (measured on a Raspberry Pi 5 with five devices:
    /// 120 ms 1.6/s, 60 ms 3.2/s, 30 ms 6.1/s per device). Android keeps the dwell of the shared options.
    /// </summary>
    public int AdvertisingDwellMs { get; set; } = 40;
}
