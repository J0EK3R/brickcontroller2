// LinuxStickLocator: finds the serial devices that may be the advertiser stick (USB identity 303A:1001) through sysfs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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
/// An <see cref="IStickLocator"/> that also lists every stick with its identity (for the UI) and can keep a stick away from the
/// connection while it is flashed.
/// </summary>
public interface IStickDirectory : IStickLocator
{
    /// <summary>
    /// The stick that BC2 advertises through (MAC, upper case), or null when none is chosen.
    /// </summary>
    string? PreferredId { get; }

    /// <summary>
    /// All devices with the identity of the stick, also reserved ones (nothing is opened).
    /// </summary>
    IReadOnlyList<StickCandidate> FindCandidates();

    /// <summary>
    /// Opens a transport to exactly this candidate (used for a one-shot probe, independent of the preference).
    /// </summary>
    /// <param name="candidate">The candidate.</param>
    IStickTransport CreateTransport(StickCandidate candidate);

    /// <summary>
    /// The device name esptool should use for this stick: the by-id link (it contains the MAC and survives renumbering of the tty).
    /// Null when the stick has no by-id link: a tty node is never used for writing, because its number can change under the job.
    /// </summary>
    /// <param name="candidate">The candidate.</param>
    string? EsptoolPath(StickCandidate candidate);

    /// <summary>
    /// Keeps the stick with this MAC out of <see cref="IStickLocator.EnumerateCandidates"/> and
    /// <see cref="IStickLocator.ListCandidatePortNames"/> until the returned handle is disposed, so that neither the hot plug poll
    /// nor a device creation opens the port while esptool writes it.
    /// </summary>
    /// <param name="mac">MAC of the stick (any case).</param>
    IDisposable Reserve(string mac);

    /// <summary>
    /// True while the stick with this MAC is reserved.
    /// </summary>
    /// <param name="mac">MAC of the stick (any case).</param>
    bool IsReserved(string mac);
}

/// <summary>
/// The rule that decides which sticks the connection may open and in which order (requirement: predictable with two sticks).
/// </summary>
public static class StickSelection
{
    /// <summary>
    /// Normalises a MAC text to upper case with colons; null for anything that is not a MAC.
    /// </summary>
    /// <param name="text">The text, for example <c>70:af:09:df:54:68</c>, <c>70-AF-09-DF-54-68</c> or <c>70af09df5468</c>.</param>
    public static string? NormalizeMac(string? text)
    {
        var digits = new string((text ?? string.Empty).Where(Uri.IsHexDigit).ToArray());
        var separators = (text ?? string.Empty).Count(c => c is ':' or '-');
        if (digits.Length != 12 || (text ?? string.Empty).Length != digits.Length + separators || (separators != 0 && separators != 5))
        {
            return null;
        }

        return string.Join(':', Enumerable.Range(0, 6).Select(i => digits.Substring(i * 2, 2))).ToUpperInvariant();
    }

    /// <summary>
    /// The candidates the connection may probe, in probe order. A preferred stick is the only one; without a preference the order is
    /// by MAC (sticks without a MAC last, then by device node) so a re-plug that renumbers the ttys does not change the choice.
    /// Reserved sticks are never included.
    /// </summary>
    /// <param name="all">All candidates.</param>
    /// <param name="preferred">The preferred MAC or null.</param>
    /// <param name="isReserved">Tells whether a MAC is reserved.</param>
    public static IReadOnlyList<StickCandidate> Usable(IEnumerable<StickCandidate> all, string? preferred, Func<string, bool> isReserved)
    {
        var wanted = NormalizeMac(preferred);
        var free = all.Where(c => c.Serial is null || !isReserved(c.Serial));
        if (wanted is not null)
        {
            return free.Where(c => string.Equals(NormalizeMac(c.Serial), wanted, StringComparison.Ordinal)).ToList();
        }

        return free
            .OrderBy(c => c.Serial is null ? 1 : 0)
            .ThenBy(c => NormalizeMac(c.Serial) ?? c.Serial, StringComparer.Ordinal)
            .ThenBy(c => c.Port, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>
/// Finds the stick candidates without opening any device. Only devices with the USB identity of the ESP32-S3 USB Serial/JTAG
/// peripheral (VID 303A, PID 1001) are candidates; every other serial device, in particular the XN297L sniffer dongle on the
/// same host, is never listed and therefore never opened. The identity is shared by all ESP32-S3 boards, so the connection
/// still confirms a candidate with the HELLO handshake (magic <c>BC2ADV</c>) before it keeps the port.
/// </summary>
public sealed class LinuxStickLocator : IStickDirectory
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
    private readonly Func<string?> _preferred;
    private readonly object _reservationLock = new();
    private readonly Dictionary<string, int> _reserved = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the locator.
    /// </summary>
    /// <param name="sysTtyRoot">Where the kernel lists the ttys (tests pass a fake tree).</param>
    /// <param name="devRoot">Where the device nodes and the by-id links are (tests pass a fake tree).</param>
    /// <param name="preferred">Reads the preferred stick (MAC) from the preferences; null = never a preference.</param>
    public LinuxStickLocator(string sysTtyRoot = "/sys/class/tty", string devRoot = "/dev", Func<string?>? preferred = null)
    {
        _sysTtyRoot = sysTtyRoot;
        _devRoot = devRoot;
        _preferred = preferred ?? (() => null);
    }

    /// <inheritdoc />
    public string? PreferredId => StickSelection.NormalizeMac(_preferred());

    /// <inheritdoc />
    public IEnumerable<IStickTransport> EnumerateCandidates()
    {
        foreach (var candidate in UsableCandidates())
        {
            yield return CreateTransport(candidate);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListCandidatePortNames() => UsableCandidates().Select(c => c.Port).ToList();

    /// <inheritdoc />
    public IStickTransport CreateTransport(StickCandidate candidate) => new LinuxSerialStickTransport(candidate.Port);

    /// <inheritdoc />
    public string? EsptoolPath(StickCandidate candidate)
        => candidate.ById is null ? null : Path.Combine(_devRoot, "serial", "by-id", candidate.ById);

    /// <inheritdoc />
    public IDisposable Reserve(string mac)
    {
        var key = StickSelection.NormalizeMac(mac) ?? throw new ArgumentException("Not a MAC address.", nameof(mac));
        lock (_reservationLock)
        {
            _reserved[key] = _reserved.GetValueOrDefault(key) + 1;
        }

        return new Reservation(this, key);
    }

    /// <inheritdoc />
    public bool IsReserved(string mac)
    {
        var key = StickSelection.NormalizeMac(mac);
        lock (_reservationLock)
        {
            return key is not null && _reserved.ContainsKey(key);
        }
    }

    /// <summary>
    /// What the connection may open now: see <see cref="StickSelection.Usable"/>.
    /// </summary>
    private IReadOnlyList<StickCandidate> UsableCandidates() => StickSelection.Usable(FindCandidates(), _preferred(), IsReserved);

    /// <summary>
    /// Handle of <see cref="Reserve"/>.
    /// </summary>
    private sealed class Reservation(LinuxStickLocator owner, string key) : IDisposable
    {
        private LinuxStickLocator? _owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } locator)
            {
                return;
            }

            lock (locator._reservationLock)
            {
                var left = locator._reserved.GetValueOrDefault(key) - 1;
                if (left <= 0)
                {
                    locator._reserved.Remove(key);
                }
                else
                {
                    locator._reserved[key] = left;
                }
            }
        }
    }

    /// <summary>
    /// All devices with the identity of the stick, sorted by device node (reserved ones included, nothing is opened).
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
