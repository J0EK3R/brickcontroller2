// Tests of the BlueZ backend logic (scan rebuild, GATT wrapper, service) with a fake IBlueZClient.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using BrickController2.Linux.Bluetooth;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Scriptable BlueZ stand-in that records calls and can inject delays and errors.
/// </summary>
internal sealed class FakeBlueZClient : IBlueZClient
{
    private readonly List<Action<BlueZDeviceInfo>> _deviceSubscribers = new();
    private readonly Dictionary<string, Action<bool>> _connectionSubscribers = new();
    private readonly Dictionary<string, Action<byte[]>> _valueSubscribers = new();
    private int _concurrent;

    public bool AdapterExists { get; set; } = true;
    public bool Powered { get; set; } = true;
    public bool AdvertisingManager { get; set; } = true;
    public bool ServicesResolve { get; set; } = true;
    public int DiscoveryStarts { get; private set; }
    public int DiscoveryStops { get; private set; }
    public int MaxConcurrentGattCalls { get; private set; }
    public TimeSpan GattDelay { get; set; } = TimeSpan.Zero;
    public int InProgressFailures { get; set; }
    public List<string> Calls { get; } = [];
    public List<(string Path, byte[] Data, bool WithResponse)> Writes { get; } = [];
    public List<BlueZDeviceInfo> KnownDevices { get; } = [];
    public List<BlueZServiceInfo> Services { get; } = [];

    public Task<bool> AdapterExistsAsync() => Task.FromResult(AdapterExists);

    public Task<bool> IsPoweredAsync() => Task.FromResult(Powered);

    public Task<bool> HasAdvertisingManagerAsync() => Task.FromResult(AdvertisingManager);
    public int? BlueZActiveInstances { get; set; } = 0;
    public Task<int?> GetActiveAdvertisingInstancesAsync() => Task.FromResult(BlueZActiveInstances);

    public Task StartDiscoveryAsync()
    {
        DiscoveryStarts++;
        return Task.CompletedTask;
    }

    public Task StopDiscoveryAsync()
    {
        DiscoveryStops++;
        return Task.CompletedTask;
    }

    public IDisposable SubscribeDeviceUpdates(Action<BlueZDeviceInfo> callback)
    {
        _deviceSubscribers.Add(callback);
        return new Unsubscribe(() => _deviceSubscribers.Remove(callback));
    }

    public void Emit(BlueZDeviceInfo device)
    {
        foreach (var subscriber in _deviceSubscribers.ToArray())
        {
            subscriber(device);
        }
    }

    public Task<BlueZDeviceInfo?> FindDeviceAsync(string address)
        => Task.FromResult(KnownDevices.FirstOrDefault(d => d.Address.Equals(address, StringComparison.OrdinalIgnoreCase)));

    public Task ConnectAsync(string devicePath, CancellationToken token)
    {
        Calls.Add("connect");
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(string devicePath)
    {
        Calls.Add("disconnect");
        return Task.CompletedTask;
    }

    public Task<bool> WaitServicesResolvedAsync(string devicePath, TimeSpan timeout, CancellationToken token) => Task.FromResult(ServicesResolve);

    public Task<IReadOnlyList<BlueZServiceInfo>> GetServicesAsync(string devicePath) => Task.FromResult<IReadOnlyList<BlueZServiceInfo>>(Services);

    public IDisposable SubscribeConnection(string devicePath, Action<bool> connectedChanged)
    {
        _connectionSubscribers[devicePath] = connectedChanged;
        return new Unsubscribe(() => _connectionSubscribers.Remove(devicePath));
    }

    public void EmitConnection(string devicePath, bool connected) => _connectionSubscribers[devicePath](connected);

    public IDisposable SubscribeCharacteristic(string characteristicPath, Action<byte[]> valueChanged)
    {
        _valueSubscribers[characteristicPath] = valueChanged;
        return new Unsubscribe(() => _valueSubscribers.Remove(characteristicPath));
    }

    public void EmitValue(string characteristicPath, byte[] value) => _valueSubscribers[characteristicPath](value);

    public async Task<byte[]> ReadValueAsync(string characteristicPath, CancellationToken token)
    {
        await Gatt(() => Calls.Add("read " + characteristicPath));
        return [1, 2, 3];
    }

    public async Task WriteValueAsync(string characteristicPath, byte[] data, bool withResponse, CancellationToken token)
        => await Gatt(() => Writes.Add((characteristicPath, data, withResponse)));

    public Task StartNotifyAsync(string characteristicPath) => Gatt(() => Calls.Add("notify+ " + characteristicPath));

    public Task StopNotifyAsync(string characteristicPath) => Gatt(() => Calls.Add("notify- " + characteristicPath));

    /// <summary>
    /// The advertisement types the transport asked for, in order (true = connectable "peripheral", false = "broadcast").
    /// </summary>
    public List<bool> AdvertisementConnectable { get; } = [];

    public Task RegisterAdvertisementAsync(int advertisementId, ushort manufacturerId, byte[] data, int intervalMs, bool connectable)
    {
        AdvertisementConnectable.Add(connectable);
        Calls.Add($"adv {advertisementId} {manufacturerId:X4} {Convert.ToHexString(data)} {intervalMs}");
        return Task.CompletedTask;
    }

    public Task UnregisterAdvertisementAsync(int advertisementId)
    {
        Calls.Add($"unadv {advertisementId}");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// One GATT call: tracks concurrency, delays, and fails with InProgress as configured.
    /// </summary>
    private async Task Gatt(Action action)
    {
        var now = Interlocked.Increment(ref _concurrent);
        MaxConcurrentGattCalls = Math.Max(MaxConcurrentGattCalls, now);
        try
        {
            if (GattDelay > TimeSpan.Zero)
            {
                await Task.Delay(GattDelay);
            }

            if (InProgressFailures > 0)
            {
                InProgressFailures--;
                throw new BlueZException("org.bluez.Error.InProgress", "Operation already in progress");
            }

            action();
        }
        finally
        {
            Interlocked.Decrement(ref _concurrent);
        }
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

public class ScanAdRebuilderTests
{
    private static BlueZDeviceInfo Device(
        string? name = null,
        Dictionary<ushort, byte[]>? manufacturer = null,
        IReadOnlyList<Guid>? uuids = null,
        Dictionary<Guid, byte[]>? serviceData = null)
        => new("/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF", "AA:BB:CC:DD:EE:FF", name, name, -60, false, false,
            manufacturer ?? new(), serviceData ?? new(), uuids ?? []);

    [Fact]
    public void ManufacturerDataGetsTheCompanyIdInFront()
    {
        var result = ScanAdRebuilder.Rebuild(Device(manufacturer: new() { [0xAC33] = [1, 2, 3] }));

        result.TryGetManufacturerData(out var data).Should().BeTrue();
        data.ToArray().Should().Equal(0x33, 0xAC, 1, 2, 3);
        result.DeviceAddress.Should().Be("AA:BB:CC:DD:EE:FF");
    }

    [Fact]
    public void NameBecomesCompleteLocalName()
    {
        var result = ScanAdRebuilder.Rebuild(Device(name: "SBrick"));

        result.DeviceName.Should().Be("SBrick");
        result.TryGetCompleteLocalName(out var name).Should().BeTrue();
        System.Text.Encoding.UTF8.GetString(name).Should().Be("SBrick");
    }

    [Fact]
    public void NoNameMeansNoLocalNameAd()
    {
        var result = ScanAdRebuilder.Rebuild(Device());

        result.TryGetCompleteLocalName(out _).Should().BeFalse();
        result.DeviceName.Should().BeEmpty();
    }

    [Fact]
    public void ServiceUuidsRoundTripThroughTheCoreParser()
    {
        var uuid = new Guid("00001623-1212-efde-1623-785feabcd123"); // LEGO hub service

        var result = ScanAdRebuilder.Rebuild(Device(uuids: [uuid, Guid.Parse("4dc591b0-857c-41de-b5f1-15abda665b0c")]));

        result.TryGetData(BluetoothLowEnergy.ADTYPE_COMPLETE_SERVICE_128BIT, out var bytes).Should().BeTrue();
        bytes.Length.Should().Be(32);
        BluetoothLowEnergy.GetGuid(bytes[..16]).Should().Be(uuid);
        BluetoothLowEnergy.GetGuid(bytes[16..]).Should().Be(Guid.Parse("4dc591b0-857c-41de-b5f1-15abda665b0c"));
    }

    [Fact]
    public void DevicePathFollowsTheBlueZNaming() => ScanAdRebuilder.DevicePath("hci0", "aa:bb:cc:dd:ee:ff").Should().Be("/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF");
}

public class LinuxBluetoothLEDeviceTests
{
    private const string DevicePath = "/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF";
    private static readonly Guid ServiceUuid = Guid.Parse("4dc591b0-857c-41de-b5f1-15abda665b0c");
    private static readonly Guid CharUuid = Guid.Parse("02b8cbcc-0e25-4bda-8790-a15f53e6010f");

    private static FakeBlueZClient Client()
    {
        var client = new FakeBlueZClient();
        client.Services.Add(new BlueZServiceInfo(DevicePath + "/service0001", ServiceUuid, [new BlueZCharacteristicInfo(DevicePath + "/service0001/char0002", CharUuid)]));
        return client;
    }

    private static async Task<(LinuxBluetoothLEDevice Device, List<IGattService> Services)> ConnectAsync(
        FakeBlueZClient client, Action<Guid, byte[]?>? notify = null, Action<IBluetoothLEDevice>? lost = null)
    {
        var device = new LinuxBluetoothLEDevice(client, DevicePath) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var services = await device.ConnectAndDiscoverServicesAsync(false, notify ?? ((_, _) => { }), lost ?? (_ => { }), CancellationToken.None);
        return (device, services!.ToList());
    }

    [Fact]
    public async Task ConnectReturnsTheServiceTreeAndRoutesNotifications()
    {
        var client = Client();
        var received = new List<(Guid, byte[]?)>();

        var (device, services) = await ConnectAsync(client, (uuid, data) => received.Add((uuid, data)));

        device.State.Should().Be(BluetoothLEDeviceState.Connected);
        services.Should().ContainSingle(s => s.Uuid == ServiceUuid).Which.Characteristics.Should().ContainSingle(c => c.Uuid == CharUuid);
        client.EmitValue(DevicePath + "/service0001/char0002", [9, 8]);
        received.Should().ContainSingle().Which.Item1.Should().Be(CharUuid);
        received[0].Item2.Should().Equal(9, 8);
    }

    [Fact]
    public async Task ServicesNotResolvedInTimeMeansNullAndDisconnect()
    {
        var client = Client();
        client.ServicesResolve = false;
        var device = new LinuxBluetoothLEDevice(client, DevicePath);

        var services = await device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);

        services.Should().BeNull();
        device.State.Should().Be(BluetoothLEDeviceState.Disconnected);
        client.Calls.Should().Contain("disconnect");
    }

    [Fact]
    public async Task UnexpectedDisconnectIsReportedOnce()
    {
        var client = Client();
        var lost = 0;
        var (device, _) = await ConnectAsync(client, lost: _ => lost++);

        client.EmitConnection(DevicePath, false);
        client.EmitConnection(DevicePath, false);

        lost.Should().Be(1);
        device.State.Should().Be(BluetoothLEDeviceState.Disconnected);
        await device.DisconnectAsync(); // the core cleans up afterwards; must not throw
    }

    [Fact]
    public async Task WritesFromManyTasksAreSerialised()
    {
        var client = Client();
        client.GattDelay = TimeSpan.FromMilliseconds(5);
        var (device, services) = await ConnectAsync(client);
        var characteristic = services[0].Characteristics.First();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => device.WriteNoResponseAsync(characteristic, [(byte)i], CancellationToken.None)));

        results.Should().OnlyContain(r => r);
        client.MaxConcurrentGattCalls.Should().Be(1, "BlueZ rejects overlapping GATT operations");
        client.Writes.Should().HaveCount(12).And.OnlyContain(w => !w.WithResponse);
    }

    [Fact]
    public async Task WriteWithResponseUsesTheRequestType()
    {
        var client = Client();
        var (device, services) = await ConnectAsync(client);

        (await device.WriteAsync(services[0].Characteristics.First(), [1], CancellationToken.None)).Should().BeTrue();

        client.Writes.Single().WithResponse.Should().BeTrue();
    }

    [Fact]
    public async Task InProgressErrorsAreRetriedThenGiveUp()
    {
        var client = Client();
        var (device, services) = await ConnectAsync(client);
        var characteristic = services[0].Characteristics.First();

        client.InProgressFailures = 2;
        (await device.WriteAsync(characteristic, [1], CancellationToken.None)).Should().BeTrue("two failures are within the retry budget");

        client.InProgressFailures = 100;
        (await device.WriteAsync(characteristic, [1], CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ReadReturnsTheValueAndOperationsFailWhenDisconnected()
    {
        var client = Client();
        var (device, services) = await ConnectAsync(client);
        var characteristic = services[0].Characteristics.First();

        (await device.ReadAsync(characteristic, CancellationToken.None)).Should().Equal(1, 2, 3);

        await device.DisconnectAsync();
        (await device.ReadAsync(characteristic, CancellationToken.None)).Should().BeNull();
        (await device.WriteAsync(characteristic, [1], CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task DisconnectStopsNotificationsAndDisconnects()
    {
        var client = Client();
        var (device, services) = await ConnectAsync(client);
        await device.EnableNotificationAsync(services[0].Characteristics.First(), CancellationToken.None);

        await device.DisconnectAsync();

        client.Calls.Should().Contain($"notify+ {DevicePath}/service0001/char0002").And.Contain($"notify- {DevicePath}/service0001/char0002");
        client.Calls.Last().Should().Be("disconnect");
        device.State.Should().Be(BluetoothLEDeviceState.Disconnected);
    }
}

public class LinuxBluetoothLEServiceTests
{
    private static BlueZDeviceInfo Info(string address, string? name = "x")
        => new(ScanAdRebuilder.DevicePath("hci0", address), address, name, name, -50, false, false, new Dictionary<ushort, byte[]>(), new Dictionary<Guid, byte[]>(), []);

    private static LinuxBluetoothLEService Service(FakeBlueZClient client, IAdvertisingTransport? transport = null)
        => new(client, "hci0", () => Task.FromResult(transport), NullLogger<LinuxBluetoothLEService>.Instance) { KnownDeviceDiscoveryTimeout = TimeSpan.FromMilliseconds(150) };

    [Fact]
    public async Task StateQueriesFollowTheAdapter()
    {
        var client = new FakeBlueZClient { Powered = false };
        var service = Service(client);

        (await service.IsBluetoothLESupportedAsync()).Should().BeTrue();
        (await service.IsBluetoothOnAsync()).Should().BeFalse();
        (await service.IsBluetoothLEAdvertisingSupportedAsync()).Should().BeFalse("no transport");

        client.AdapterExists = false;
        (await service.IsBluetoothLESupportedAsync()).Should().BeFalse();
        (await service.IsBluetoothOnAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task ScanDeliversRebuiltResultsAndStopsDiscoveryOnCancel()
    {
        var client = new FakeBlueZClient();
        var service = Service(client);
        var results = new List<ScanResult>();
        using var cts = new CancellationTokenSource();

        var scan = service.ScanDevicesAsync(results.Add, cts.Token);
        await Wait.UntilAsync(() => client.DiscoveryStarts == 1);
        client.Emit(Info("AA:BB:CC:DD:EE:01", "SBrick"));
        client.Emit(Info("AA:BB:CC:DD:EE:01", "SBrick")); // updates with unchanged RSSI must still reach the core
        cts.Cancel();

        (await scan).Should().BeTrue();
        results.Should().HaveCount(2).And.OnlyContain(r => r.DeviceName == "SBrick");
        client.DiscoveryStops.Should().Be(1);
    }

    [Fact]
    public async Task OnlyOneScanAtATime()
    {
        var client = new FakeBlueZClient();
        var service = Service(client);
        using var cts = new CancellationTokenSource();
        var first = service.ScanDevicesAsync(_ => { }, cts.Token);
        await Wait.UntilAsync(() => client.DiscoveryStarts == 1);

        (await service.ScanDevicesAsync(_ => { }, CancellationToken.None)).Should().BeFalse();

        cts.Cancel();
        await first;
    }

    [Fact]
    public async Task KnownDeviceComesFromBlueZsCacheAndIsReused()
    {
        var client = new FakeBlueZClient();
        client.KnownDevices.Add(Info("AA:BB:CC:DD:EE:02"));
        var service = Service(client);

        var first = await service.GetKnownDeviceAsync("AA:BB:CC:DD:EE:02");
        var second = await service.GetKnownDeviceAsync("AA:BB:CC:DD:EE:02");

        first.Should().NotBeNull().And.BeSameAs(second);
        client.DiscoveryStarts.Should().Be(0);
    }

    [Fact]
    public async Task UnknownDeviceTriggersAShortDiscoveryAndTimesOutToNull()
    {
        var client = new FakeBlueZClient();
        var service = Service(client);

        (await service.GetKnownDeviceAsync("AA:BB:CC:DD:EE:03")).Should().BeNull();

        client.DiscoveryStarts.Should().Be(1);
        client.DiscoveryStops.Should().Be(1);
    }

    [Fact]
    public async Task UnknownDeviceThatShowsUpDuringDiscoveryIsReturned()
    {
        var client = new FakeBlueZClient();
        var service = Service(client);
        service.KnownDeviceDiscoveryTimeout = TimeSpan.FromSeconds(5);

        var task = service.GetKnownDeviceAsync("AA:BB:CC:DD:EE:04");
        await Wait.UntilAsync(() => client.DiscoveryStarts == 1);
        client.Emit(Info("aa:bb:cc:dd:ee:04"));

        (await task).Should().NotBeNull();
    }

    [Fact]
    public async Task AdvertiserDeviceNeedsATransport()
    {
        var client = new FakeBlueZClient();

        Service(client).CreateBluetoothLEAdvertiserDevice().Should().BeNull();
        Service(client, new BlueZAdvertisingTransport(client)).CreateBluetoothLEAdvertiserDevice().Should().NotBeNull();
        (await Service(client, new BlueZAdvertisingTransport(client)).IsBluetoothLEAdvertisingSupportedAsync()).Should().BeTrue();
    }
}
