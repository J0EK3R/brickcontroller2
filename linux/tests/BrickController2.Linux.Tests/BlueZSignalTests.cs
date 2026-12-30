// BlueZClient against a private message bus with a fake org.bluez: real D-Bus messages go through the library, so the shapes
// of the decoded values are the real ones (a fake VariantValue built by hand once hid a decoding bug that broke every scan).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using FluentAssertions;
using Tmds.DBus.Protocol;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// A private dbus-daemon on a socket path of our own (so it can be restarted under the same address) and a fake
/// <c>org.bluez</c> on it.
/// </summary>
internal sealed class FakeBlueZBus : IAsyncDisposable
{
    public const string DevicePath = "/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF";

    private readonly string _socket;
    private Process? _daemon;
    private DBusConnection? _bluez;

    /// <summary>
    /// Creates the fake on a fresh socket path, or on the path of an earlier instance (a restarted bus).
    /// </summary>
    public FakeBlueZBus(string? address = null)
        => _socket = address is null ? Path.Combine(Path.GetTempPath(), "bc2-bus-" + Guid.NewGuid().ToString("N")) : address["unix:path=".Length..];

    public string Address => "unix:path=" + _socket;

    /// <summary>
    /// Starts the daemon and the fake service; false (and nothing started) when dbus-daemon is not installed.
    /// </summary>
    public async Task<bool> StartAsync()
    {
        try
        {
            _daemon = Process.Start(new ProcessStartInfo("dbus-daemon", $"--session --nofork --address={Address}") { UseShellExecute = false })!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }

        for (var i = 0; i < 100 && !File.Exists(_socket); i++)
        {
            await Task.Delay(20);
        }

        _bluez = new DBusConnection(Address);
        await _bluez.ConnectAsync();
        _bluez.AddMethodHandler(new PoweredAdapter());
        await _bluez.RequestNameAsync("org.bluez");
        return true;
    }

    /// <summary>
    /// Kills the daemon (every client connection dies with it).
    /// </summary>
    public void Kill()
    {
        _daemon!.Kill();
        _daemon.WaitForExit();
        _bluez!.Dispose();
        File.Delete(_socket);
    }

    /// <summary>
    /// Sends <c>InterfacesAdded</c> for a device with the given properties, shaped like BlueZ sends it.
    /// </summary>
    public void SendDeviceAdded(Action<Dictionary<string, VariantValue>> fill)
    {
        var props = new Dictionary<string, VariantValue> { ["Address"] = VariantValue.String("AA:BB:CC:DD:EE:FF"), ["RSSI"] = VariantValue.Int16(-40) };
        fill(props);
        var writer = _bluez!.GetMessageWriter();
        try
        {
            writer.WriteSignalHeader(null, "/", "org.freedesktop.DBus.ObjectManager", "InterfacesAdded", "oa{sa{sv}}");
            writer.WriteObjectPath(DevicePath);
            var interfaces = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("org.bluez.Device1");
            writer.WriteDictionary(props);
            writer.WriteDictionaryEnd(interfaces);
            _bluez.TrySendMessage(writer.CreateMessage());
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_daemon is { HasExited: false })
        {
            Kill();
        }

        _daemon?.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// <c>Properties.Get</c> of the adapter: Powered = true.
    /// </summary>
    private sealed class PoweredAdapter : IPathMethodHandler
    {
        public string Path => "/org/bluez/hci0";

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            using var writer = context.CreateReplyWriter("v");
            writer.WriteVariant(VariantValue.Bool(true));
            context.Reply(writer.CreateMessage());
            return ValueTask.CompletedTask;
        }
    }
}

public class BlueZSignalTests
{
    private static readonly byte[] Payload = [0xAA, 0xBB, 0xCC];

    /// <summary>
    /// Sends the signal again and again until the subscription (which registers asynchronously) has received something.
    /// </summary>
    private static async Task<bool> SendUntilAsync(FakeBlueZBus bus, Action<Dictionary<string, VariantValue>> fill, Func<bool> received)
    {
        for (var i = 0; i < 100 && !received(); i++)
        {
            bus.SendDeviceAdded(fill);
            await Task.Delay(50);
        }

        return received();
    }

    private static void ManufacturerData(Dictionary<string, VariantValue> props)
        => props["ManufacturerData"] = new Dict<ushort, VariantValue> { { 0xFFF0, VariantValue.Array(Payload) } }.AsVariantValue();

    [Fact]
    public async Task ManufacturerDataOfARealSignalIsDecoded()
    {
        await using var bus = new FakeBlueZBus();
        if (!await bus.StartAsync())
        {
            Assert.Skip("dbus-daemon is not installed");
            return;
        }

        await using var client = new BlueZClient("hci0", bus.Address);
        var seen = new ConcurrentQueue<BlueZDeviceInfo>();
        using var subscription = client.SubscribeDeviceUpdates(seen.Enqueue);

        (await SendUntilAsync(bus, ManufacturerData, () => !seen.IsEmpty)).Should().BeTrue();

        seen.TryPeek(out var device).Should().BeTrue();
        device!.ManufacturerData.Should().ContainKey(0xFFF0);
        device.ManufacturerData[0xFFF0].Should().Equal(Payload);
        device.Rssi.Should().Be(-40);
    }

    [Fact]
    public async Task MalformedManufacturerDataIsSkippedAndTheDeviceStillArrives()
    {
        await using var bus = new FakeBlueZBus();
        if (!await bus.StartAsync())
        {
            Assert.Skip("dbus-daemon is not installed");
            return;
        }

        await using var client = new BlueZClient("hci0", bus.Address);
        var seen = new ConcurrentQueue<BlueZDeviceInfo>();
        using var subscription = client.SubscribeDeviceUpdates(seen.Enqueue);

        // a string where bytes are expected, next to a good entry
        var received = await SendUntilAsync(
            bus,
            props => props["ManufacturerData"] = new Dict<ushort, VariantValue> { { 1, VariantValue.String("not bytes") }, { 2, VariantValue.Array(Payload) } }.AsVariantValue(),
            () => !seen.IsEmpty);

        received.Should().BeTrue();
        seen.TryPeek(out var device).Should().BeTrue();
        device!.ManufacturerData.Keys.Should().Equal((ushort)2);
    }

    [Fact]
    public async Task ExceptionInAHandlerDoesNotCloseTheConnection()
    {
        await using var bus = new FakeBlueZBus();
        if (!await bus.StartAsync())
        {
            Assert.Skip("dbus-daemon is not installed");
            return;
        }

        await using var client = new BlueZClient("hci0", bus.Address);
        var calls = 0;
        using var subscription = client.SubscribeDeviceUpdates(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("handler bug");
        });

        (await SendUntilAsync(bus, ManufacturerData, () => Volatile.Read(ref calls) >= 2)).Should().BeTrue("later signals still arrive");
        (await client.IsPoweredAsync()).Should().BeTrue("calls still work");
    }

    [Fact]
    public async Task ALostConnectionIsReplacedAndTheSubscriptionComesBack()
    {
        var bus = new FakeBlueZBus();
        if (!await bus.StartAsync())
        {
            Assert.Skip("dbus-daemon is not installed");
            return;
        }

        await using var client = new BlueZClient("hci0", bus.Address);
        var seen = new ConcurrentQueue<BlueZDeviceInfo>();
        using var subscription = client.SubscribeDeviceUpdates(seen.Enqueue);
        (await SendUntilAsync(bus, ManufacturerData, () => !seen.IsEmpty)).Should().BeTrue();

        // bus (and with it bluetoothd's side) vanishes and comes back under the same address
        bus.Kill();
        await using var second = new FakeBlueZBus(bus.Address);
        (await second.StartAsync()).Should().BeTrue();

        (await client.IsPoweredAsync()).Should().BeTrue("the next call opens a new connection");
        seen.Clear();
        (await SendUntilAsync(second, ManufacturerData, () => !seen.IsEmpty)).Should().BeTrue("the signal subscription was made again");
    }
}
