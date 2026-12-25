// LinuxStickLocator: finds the serial devices that may be the advertiser stick (USB identity 303A:1001) through sysfs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// One serial device that carries the USB identity of the stick.
/// </summary>
/// <param name="Port">Device node, for example /dev/ttyACM1.</param>
/// <param name="ById">Stable link name below /dev/serial/by-id, or null when udev made none.</param>
/// <param name="Vid">USB vendor id as four hex digits.</param>
/// <param name="Pid">USB product id as four hex digits.</param>
/// <param name="Serial">USB serial number (the MAC of the chip), or null.</param>
public sealed record StickCandidate(string Port, string? ById, string Vid, string Pid, string? Serial);

/// <summary>
/// Finds the stick candidates without opening any device. Only devices with the USB identity of the ESP32-S3 USB Serial/JTAG
/// peripheral (VID 303A, PID 1001) are candidates; every other serial device, in particular the XN297L sniffer dongle on the
/// same host, is never listed and therefore never opened. The identity is shared by all ESP32-S3 boards, so the connection
/// still confirms a candidate with the HELLO handshake (magic <c>BC2ADV</c>) before it keeps the port.
/// </summary>
public sealed class LinuxStickLocator : IStickLocator
{
    /// <summary>
    /// USB vendor id of Espressif.
    /// </summary>
    public const string StickVid = "303a";

    /// <summary>
    /// USB product id of the USB Serial/JTAG peripheral of the ESP32-S3.
    /// </summary>
    public const string StickPid = "1001";

    private readonly string _sysTtyRoot;
    private readonly string _devRoot;

    /// <summary>
    /// Creates the locator.
    /// </summary>
    /// <param name="sysTtyRoot">Where the kernel lists the ttys (tests pass a fake tree).</param>
    /// <param name="devRoot">Where the device nodes and the by-id links are (tests pass a fake tree).</param>
    public LinuxStickLocator(string sysTtyRoot = "/sys/class/tty", string devRoot = "/dev")
    {
        _sysTtyRoot = sysTtyRoot;
        _devRoot = devRoot;
    }

    /// <inheritdoc />
    public IEnumerable<IStickTransport> EnumerateCandidates()
    {
        foreach (var candidate in FindCandidates())
        {
            yield return new LinuxSerialStickTransport(candidate.Port);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListCandidatePortNames() => FindCandidates().Select(c => c.Port).ToList();

    /// <summary>
    /// All devices with the identity of the stick, sorted by device node.
    /// </summary>
    public IReadOnlyList<StickCandidate> FindCandidates()
    {
        var result = new List<StickCandidate>();
        if (!Directory.Exists(_sysTtyRoot))
        {
            return result;
        }

        var byId = ReadByIdLinks();
        foreach (var directory in Directory.EnumerateDirectories(_sysTtyRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(directory);
            if (!name.StartsWith("ttyACM", StringComparison.Ordinal) && !name.StartsWith("ttyUSB", StringComparison.Ordinal))
            {
                continue;
            }

            // the interface directory is "device", its parent is the USB device with idVendor / idProduct / serial
            var usbDevice = UsbDeviceOf(directory);
            if (usbDevice is null)
            {
                continue;
            }

            var vid = ReadAttribute(usbDevice, "idVendor");
            var pid = ReadAttribute(usbDevice, "idProduct");
            if (!string.Equals(vid, StickVid, StringComparison.OrdinalIgnoreCase) || !string.Equals(pid, StickPid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var port = Path.Combine(_devRoot, name);
            result.Add(new StickCandidate(port, byId.GetValueOrDefault(name), StickVid, StickPid, ReadAttribute(usbDevice, "serial")));
        }

        return result;
    }

    /// <summary>
    /// The sysfs directory of the USB device behind a tty: the link <c>device</c> points to the USB interface, its parent is the device.
    /// Links are resolved first because a textual <c>..</c> would be collapsed by the path handling before the kernel follows a link.
    /// </summary>
    private static string? UsbDeviceOf(string ttyDirectory)
    {
        try
        {
            // /sys/class/tty/ttyACM1 is itself a link into /sys/devices: the relative link "device" inside it only makes sense
            // from its real place, so the class link is resolved first
            var tty = new DirectoryInfo(ttyDirectory);
            var realTty = tty.ResolveLinkTarget(returnFinalTarget: true) ?? tty;
            var link = new DirectoryInfo(Path.Combine(realTty.FullName, "device"));
            var target = link.ResolveLinkTarget(returnFinalTarget: true) ?? link;
            return target.Exists ? Path.GetDirectoryName(target.FullName.TrimEnd('/')) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Maps device name (ttyACM1) to the name of its link in /dev/serial/by-id.
    /// </summary>
    private Dictionary<string, string> ReadByIdLinks()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var directory = Path.Combine(_devRoot, "serial", "by-id");
        if (!Directory.Exists(directory))
        {
            return map;
        }

        foreach (var link in Directory.EnumerateFileSystemEntries(directory))
        {
            var target = new FileInfo(link).LinkTarget;
            if (target is not null)
            {
                map[Path.GetFileName(target)] = Path.GetFileName(link);
            }
        }

        return map;
    }

    /// <summary>
    /// Reads one sysfs attribute (a single line); null when it does not exist.
    /// </summary>
    private static string? ReadAttribute(string directory, string attribute)
    {
        try
        {
            var text = File.ReadAllText(Path.Combine(directory, attribute)).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
