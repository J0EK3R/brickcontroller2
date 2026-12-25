// TestSupport: shared helpers for the host tests (temp data folder, composed container with the simulated Bluetooth stack).
using System;
using System.IO;
using System.Threading.Tasks;
using Autofac;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Linux.Composition;
using BrickController2.Linux.Simulation;
using BrickController2.Web.Services;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Tests that change process wide state (XDG_DATA_HOME, which the core uses for its databases) run one after another.
/// </summary>
[CollectionDefinition("process-environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
}

/// <summary>
/// A temporary data folder that is deleted again.
/// </summary>
public sealed class TempDir : IDisposable
{
    /// <summary>
    /// Creates the folder.
    /// </summary>
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bc2-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    /// <summary>
    /// Full path of the folder.
    /// </summary>
    public string Path { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}

/// <summary>
/// Login state for service level tests: no login.
/// </summary>
public sealed class StubAccess : IWebAccess
{
    public bool Required => false;

    public string Token => "test-token";

    public bool TokenFromEnvironment => false;

    public bool BlockEmbedding => false;
}

/// <summary>
/// A fully composed host (real core, simulated Bluetooth, web services) with fast timings, for service level tests.
/// </summary>
public sealed class Harness : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string? _oldXdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");

    private Harness()
    {
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _dir.Path);
        var options = new LinuxHostOptions { DataDirectory = _dir.Path, Simulate = true };
        var info = new HostInfo("test", DateTimeOffset.UtcNow, _dir.Path, true, "hci0", "auto", "http://test");
        Container = HostComposition.Build(options, null, [new WebServicesModule(info, new LogBuffer(), new StubAccess())], b =>
        {
            // fast watchdog and a short circuit grace so the dead-man tests run in a blink
            b.RegisterInstance(new PlayOptions { WatchdogInterval = TimeSpan.FromMilliseconds(30), ConnectTimeout = TimeSpan.FromSeconds(10) });
            b.Register(_ => new CircuitRegistry(TimeSpan.FromMilliseconds(250))).AsSelf().As<ICircuitRegistry>().SingleInstance();
        });
    }

    /// <summary>
    /// The composed container.
    /// </summary>
    public IContainer Container { get; }

    /// <summary>
    /// The simulated Bluetooth stack.
    /// </summary>
    public SimulatedBluetoothLEService Sim => Container.Resolve<SimulatedBluetoothLEService>();

    /// <summary>
    /// Circuit registry used by the services.
    /// </summary>
    public CircuitRegistry Circuits => Container.Resolve<CircuitRegistry>();

    /// <summary>
    /// Creates the harness and loads devices and creations like the host does at start.
    /// </summary>
    public static async Task<Harness> CreateAsync()
    {
        var harness = new Harness();
        await harness.Container.Resolve<IDeviceManager>().LoadDevicesAsync();
        await harness.Container.Resolve<ICreationManager>().LoadCreationsAndSequencesAsync();
        return harness;
    }

    /// <summary>
    /// Adds the simulated SBrick as a saved device.
    /// </summary>
    public async Task<Device> AddSBrickAsync()
    {
        var manager = Container.Resolve<IDeviceManager>();
        await manager.CreateDeviceAsync(DeviceType.SBrick, "SBrick", SimulatedBluetoothLEService.SBrickAddress, []);
        return manager.GetDeviceById($"SBrick#{SimulatedBluetoothLEService.SBrickAddress}")!;
    }

    /// <summary>
    /// Creates a creation with one profile that drives channel 0 of the device with the X axis of "Controller 1".
    /// </summary>
    public async Task<(Creation Creation, ControllerProfile Profile)> AddAxisCreationAsync(Device device)
    {
        var creations = Container.Resolve<ICreationManager>();
        var creation = await creations.AddCreationAsync("Car");
        var profile = await creations.AddControllerProfileAsync(creation, "Drive");
        var controllerEvent = await creations.AddOrGetControllerEventAsync(profile, "Controller 1",
            BrickController2.PlatformServices.InputDevice.InputDeviceEventType.Axis, "X");
        await creations.AddOrUpdateControllerActionAsync(controllerEvent, device.Id, 0, false, ControllerButtonType.Normal,
            ControllerAxisType.Normal, ControllerAxisCharacteristic.Linear, 100, 100, 0, ChannelOutputType.NormalMotor, 0, 0, 0,
            string.Empty, string.Empty, default);
        return (creation, profile);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Container.Dispose();
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _oldXdg);
        _dir.Dispose();
    }
}

/// <summary>
/// Polling helper: waits until a condition holds (real time, short steps) instead of sleeping a fixed time.
/// </summary>
public static class Wait
{
    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for the condition.
    /// </summary>
    /// <returns>True when the condition became true.</returns>
    public static async Task<bool> UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }
}
