// StickRig: a stick service on the fake stick firmware of the shared tests, with preferences in a temp folder.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.Platform;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;
using Microsoft.Extensions.Logging.Abstractions;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// The service under test wired to a <see cref="FakeStickLocator"/>: "plugging" a stick = adding a <see cref="FakeStickDevice"/> to the locator.
/// The connection runs on the real clock (the fake firmware answers synchronously), the fake firmware on a manual clock that never moves, so it
/// never times out by itself.
/// </summary>
internal sealed class StickRig : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("bc2-stick").FullName;

    /// <summary>
    /// Creates the rig.
    /// </summary>
    /// <param name="plugged">Plug a stick into port /dev/ttyACM1 right away.</param>
    /// <param name="maxSets">Sets of the fake stick.</param>
    public StickRig(bool plugged = true, int maxSets = 5)
    {
        Locator = new FakeStickLocator();
        Preferences = new JsonPreferencesService(Path.Combine(_folder, "preferences.json"));
        StickDirectory = new FakeStickDirectory(Locator, () =>
        {
            // the one-shot hook lets a test change something while the service looks at the sticks (in the middle of a poll step)
            var hook = Interlocked.Exchange(ref _onStickLookup, null);
            hook?.Invoke();
            return LinuxStickService.ReadPreferredId(Preferences);
        });
        Service = NewService();
        if (plugged)
        {
            Plug(maxSets);
        }
    }

    private Action? _onStickLookup;

    /// <summary>
    /// Runs the action once, the next time the service looks at the plugged in sticks.
    /// </summary>
    /// <param name="action">The action.</param>
    public void OnNextStickLookup(Action action) => _onStickLookup = action;

    public FakeStickLocator Locator { get; }

    /// <summary>
    /// The identity layer on top of <see cref="Locator"/> (MACs, preferred stick, reservation); this is what the service sees.
    /// </summary>
    public FakeStickDirectory StickDirectory { get; }

    /// <summary>
    /// MAC of the stick on /dev/ttyACM1.
    /// </summary>
    public const string FirstMac = "9C:CC:01:E0:5E:1C";

    public JsonPreferencesService Preferences { get; }

    public LinuxStickService Service { get; private set; }

    public FakeStickDevice? Stick { get; private set; }

    public string Folder => _folder;

    /// <summary>
    /// Plugs a stick into the port.
    /// </summary>
    public FakeStickDevice Plug(int maxSets = 5)
    {
        Stick = new FakeStickDevice(new ManualTimeProvider(), maxSets);
        Locator.Ports["/dev/ttyACM1"] = Stick;
        StickDirectory.Serials["/dev/ttyACM1"] = FirstMac;
        return Stick;
    }

    /// <summary>
    /// Plugs another stick (any firmware behaviour through the returned device) into a port.
    /// </summary>
    /// <param name="port">Device node, for example /dev/ttyACM0.</param>
    /// <param name="mac">MAC of the board.</param>
    /// <param name="maxSets">Sets of the fake firmware.</param>
    public FakeStickDevice PlugAt(string port, string mac, int maxSets = 5)
    {
        var device = new FakeStickDevice(new ManualTimeProvider(), maxSets);
        Locator.Ports[port] = device;
        StickDirectory.Serials[port] = mac;
        return device;
    }

    /// <summary>
    /// Pulls the stick: the port disappears and the open transport reports the loss.
    /// </summary>
    public void Unplug()
    {
        Locator.Ports.Remove("/dev/ttyACM1");
        Stick?.Transport?.Unplug();
    }

    /// <summary>
    /// A second service on the same preferences (a restart of the host).
    /// </summary>
    public LinuxStickService Restart()
    {
        Service.Dispose();
        Service = NewService();
        return Service;
    }

    /// <summary>
    /// Waits until the condition holds (real time, at most 5 s by default).
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <param name="seconds">Longest wait in seconds.</param>
    public static async Task<bool> UntilAsync(Func<bool> condition, int seconds = 5)
    {
        for (var i = 0; i < seconds * 40 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        return condition();
    }

    /// <summary>
    /// Creates a device the way the Bluetooth service does and starts it.
    /// </summary>
    public static async Task<IBluetoothLEAdvertiserDevice> StartDeviceAsync(LinuxStickService service, AdvertisingInterval interval = AdvertisingInterval.Min, TxPowerLevel tx = TxPowerLevel.Max)
    {
        var device = service.TryCreateAdvertiserDevice() ?? throw new InvalidOperationException("no device");
        await device.StartAdvertiseAsync(interval, tx, 0xFF00, new byte[] { 1, 2, 3 });
        return device;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Service.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private LinuxStickService NewService() => new(StickDirectory, Preferences, NullLoggerFactory.Instance, pollInterval: TimeSpan.FromMilliseconds(20), createProbeTimeout: TimeSpan.FromSeconds(30));
}
