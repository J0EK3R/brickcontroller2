using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Ble;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpBleCaptureTests
{
    private readonly McpBuffers _buffers = new();
    private readonly Mock<IBluetoothLEService> _inner = new();
    private readonly Mock<IBluetoothLEDevice> _device = new();
    private readonly Mock<IGattCharacteristic> _characteristic = new();
    private readonly Guid _uuid = Guid.NewGuid();
    private readonly TrafficCapturingBluetoothLEService _service;

    public McpBleCaptureTests()
    {
        _characteristic.SetupGet(c => c.Uuid).Returns(_uuid);
        _inner.Setup(s => s.GetKnownDeviceAsync("AA")).ReturnsAsync(_device.Object);
        _service = new TrafficCapturingBluetoothLEService(_inner.Object, _buffers.Ble, _buffers.Time);
    }

    private async Task<IBluetoothLEDevice> GetDeviceAsync() => (await _service.GetKnownDeviceAsync("AA"))!;

    private IReadOnlyList<BleTrafficEntry> Entries() => _buffers.Ble.Entries.ReadSince(0, 100).Entries.Select(e => e.Item).ToList();

    [Fact]
    public async Task GetKnownDevice_Unknown_ReturnsNull()
    {
        _inner.Setup(s => s.GetKnownDeviceAsync("ZZ")).ReturnsAsync((IBluetoothLEDevice?)null);

        (await _service.GetKnownDeviceAsync("ZZ")).Should().BeNull();
    }

    [Fact]
    public async Task Write_IsForwardedAndCaptured()
    {
        var data = new byte[] { 1, 2, 3 };
        _device.Setup(d => d.WriteAsync(_characteristic.Object, data, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var device = await GetDeviceAsync();

        var ok = await device.WriteAsync(_characteristic.Object, data, CancellationToken.None);

        ok.Should().BeTrue();
        var entry = Entries().Single();
        entry.Address.Should().Be("AA");
        entry.Direction.Should().Be(BleDirection.Tx);
        entry.Kind.Should().Be(BleKind.Write);
        entry.Characteristic.Should().Be(_uuid);
        entry.Data.Should().Equal(1, 2, 3);
        entry.Ok.Should().BeTrue();
    }

    [Fact]
    public async Task WriteNoResponse_IsCapturedAsSuchAndFailureFlagIsKept()
    {
        _device.Setup(d => d.WriteNoResponseAsync(_characteristic.Object, It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var device = await GetDeviceAsync();

        (await device.WriteNoResponseAsync(_characteristic.Object, [5], CancellationToken.None)).Should().BeFalse();

        Entries().Single().Should().Match<BleTrafficEntry>(e => e.Kind == BleKind.WriteNoResponse && !e.Ok);
    }

    [Fact]
    public async Task Write_Exception_IsRethrownUnchangedAndCaptured()
    {
        var exception = new InvalidOperationException("gatt failed");
        _device.Setup(d => d.WriteAsync(_characteristic.Object, It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ThrowsAsync(exception);
        var device = await GetDeviceAsync();

        var act = () => device.WriteAsync(_characteristic.Object, [1], CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(exception);
        Entries().Single().Should().Match<BleTrafficEntry>(e => !e.Ok && e.Error == "gatt failed");
    }

    [Fact]
    public async Task Write_CapturedDataIsACopy()
    {
        var data = new byte[] { 1, 2, 3 };
        _device.Setup(d => d.WriteAsync(_characteristic.Object, data, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var device = await GetDeviceAsync();

        await device.WriteAsync(_characteristic.Object, data, CancellationToken.None);
        data[0] = 99;

        Entries().Single().Data.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Write_PayloadChangedWhileInFlight_CapturesTheSentBytes()
    {
        var data = new byte[] { 1, 2, 3 };
        _device.Setup(d => d.WriteAsync(_characteristic.Object, data, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                data[0] = 99; // the caller reuses its buffer while the write is in flight: changed before the call returns
                return Task.FromResult(true);
            });
        var device = await GetDeviceAsync();

        await device.WriteAsync(_characteristic.Object, data, CancellationToken.None);

        Entries().Single().Data.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Read_ReturnsDataAndCapturesAsRx()
    {
        _device.Setup(d => d.ReadAsync(_characteristic.Object, It.IsAny<CancellationToken>())).ReturnsAsync(new byte[] { 4, 5 });
        var device = await GetDeviceAsync();

        var data = await device.ReadAsync(_characteristic.Object, CancellationToken.None);

        data.Should().Equal(4, 5);
        Entries().Single().Should().Match<BleTrafficEntry>(e => e.Direction == BleDirection.Rx && e.Kind == BleKind.Read);
    }

    [Fact]
    public async Task Read_NullResult_IsCapturedAsFailed()
    {
        _device.Setup(d => d.ReadAsync(_characteristic.Object, It.IsAny<CancellationToken>())).ReturnsAsync((byte[]?)null);
        var device = await GetDeviceAsync();

        (await device.ReadAsync(_characteristic.Object, CancellationToken.None)).Should().BeNull();

        Entries().Single().Ok.Should().BeFalse();
    }

    [Fact]
    public async Task Connect_NotificationsAndRemoteDisconnect_AreCapturedAndForwarded()
    {
        Action<Guid, byte[]?>? notify = null;
        Action<IBluetoothLEDevice>? disconnected = null;
        IEnumerable<IGattService> services = [];
        _device.Setup(d => d.ConnectAndDiscoverServicesAsync(true, It.IsAny<Action<Guid, byte[]?>>(), It.IsAny<Action<IBluetoothLEDevice>>(), It.IsAny<CancellationToken>()))
            .Callback<bool, Action<Guid, byte[]?>, Action<IBluetoothLEDevice>, CancellationToken>((_, n, d, _) => { notify = n; disconnected = d; })
            .ReturnsAsync(services);
        var device = await GetDeviceAsync();
        var received = new List<(Guid, byte[]?)>();
        var disconnectCalls = 0;

        var result = await device.ConnectAndDiscoverServicesAsync(true, (g, d) => received.Add((g, d)), _ => disconnectCalls++, CancellationToken.None);
        notify!(_uuid, [0xAA]);
        disconnected!(_device.Object);

        result.Should().BeSameAs(services);
        received.Should().ContainSingle().Which.Item2.Should().Equal(0xAA);
        disconnectCalls.Should().Be(1);
        Entries().Select(e => (e.Kind, e.Direction)).Should().Equal(
            (BleKind.Connect, BleDirection.Tx), (BleKind.Notify, BleDirection.Rx), (BleKind.Disconnect, BleDirection.Rx));
    }

    [Fact]
    public async Task Connect_Failure_IsCapturedAndRethrown()
    {
        _device.Setup(d => d.ConnectAndDiscoverServicesAsync(It.IsAny<bool>(), It.IsAny<Action<Guid, byte[]?>>(), It.IsAny<Action<IBluetoothLEDevice>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("timeout"));
        var device = await GetDeviceAsync();

        var act = () => device.ConnectAndDiscoverServicesAsync(false, (_, _) => { }, _ => { }, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        Entries().Single().Should().Match<BleTrafficEntry>(e => e.Kind == BleKind.Connect && !e.Ok);
    }

    [Fact]
    public async Task Disconnect_NotificationsSubscribe_AreCapturedAndStateIsPassedThrough()
    {
        _device.SetupGet(d => d.State).Returns(BluetoothLEDeviceState.Connected);
        _device.Setup(d => d.EnableNotificationAsync(_characteristic.Object, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _device.Setup(d => d.DisableNotificationAsync(_characteristic.Object, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _device.Setup(d => d.DisconnectAsync()).Returns(Task.CompletedTask);
        var device = await GetDeviceAsync();

        await device.EnableNotificationAsync(_characteristic.Object, CancellationToken.None);
        await device.DisableNotificationAsync(_characteristic.Object, CancellationToken.None);
        await device.DisconnectAsync();

        device.State.Should().Be(BluetoothLEDeviceState.Connected);
        Entries().Select(e => e.Kind).Should().Equal(BleKind.Subscribe, BleKind.Unsubscribe, BleKind.Disconnect);
    }

    [Fact]
    public void Advertiser_StartUpdateStop_AreCapturedAndForwarded()
    {
        var advertiser = new Mock<IBluetoothLEAdvertiserDevice>();
        _inner.Setup(s => s.CreateBluetoothLEAdvertiserDevice()).Returns(advertiser.Object);
        advertiser.Setup(a => a.StartAdvertiseAsync(It.IsAny<AdvertisingInterval>(), It.IsAny<TxPowerLevel>(), It.IsAny<ushort>(), It.IsAny<byte[]>())).Returns(Task.CompletedTask);
        advertiser.Setup(a => a.UpdateAdvertisedDataAsync(It.IsAny<ushort>(), It.IsAny<byte[]>())).Returns(Task.CompletedTask);
        advertiser.Setup(a => a.StopAdvertiseAsync()).Returns(Task.CompletedTask);
        var wrapped = _service.CreateBluetoothLEAdvertiserDevice()!;
        var telegram = new byte[] { 0x10, 0x20 };

        wrapped.StartAdvertiseAsync(AdvertisingInterval.Min, TxPowerLevel.Max, 0xFFF0, telegram).Wait();
        telegram[0] = 0x11;
        wrapped.UpdateAdvertisedDataAsync(0xFFF0, telegram).Wait();
        wrapped.StopAdvertiseAsync().Wait();
        wrapped.Dispose();

        var entries = Entries();
        entries.Select(e => e.Kind).Should().Equal(BleKind.Advertise, BleKind.AdvertiseUpdate, BleKind.AdvertiseStop);
        entries[0].Data.Should().Equal(0x10, 0x20);
        entries[1].Data.Should().Equal(0x11, 0x20);
        entries[0].ManufacturerId.Should().Be(0xFFF0);
        entries[0].Address.Should().BeNull();
        advertiser.Verify(a => a.Dispose(), Times.Once);
    }

    [Fact]
    public void Advertiser_NoneAvailable_ReturnsNull()
    {
        _inner.Setup(s => s.CreateBluetoothLEAdvertiserDevice()).Returns((IBluetoothLEAdvertiserDevice?)null);

        _service.CreateBluetoothLEAdvertiserDevice().Should().BeNull();
    }

    [Fact]
    public async Task CaptureDisabled_NothingIsRecordedButCallsStillForwarded()
    {
        var disabled = new McpBuffers(capture: false);
        var service = new TrafficCapturingBluetoothLEService(_inner.Object, disabled.Ble, disabled.Time);
        _device.Setup(d => d.WriteAsync(_characteristic.Object, It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var device = (await service.GetKnownDeviceAsync("AA"))!;

        (await device.WriteAsync(_characteristic.Object, [1], CancellationToken.None)).Should().BeTrue();

        disabled.Ble.Entries.Count.Should().Be(0);
        _device.Verify(d => d.WriteAsync(_characteristic.Object, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScanDevices_ForwardsResultsAndThrottlesCapturePerAddress()
    {
        Action<ScanResult>? callback = null;
        _inner.Setup(s => s.ScanDevicesAsync(It.IsAny<Action<ScanResult>>(), It.IsAny<CancellationToken>()))
            .Callback<Action<ScanResult>, CancellationToken>((cb, _) => callback = cb)
            .ReturnsAsync(true);
        var forwarded = 0;
        await _service.ScanDevicesAsync(_ => forwarded++, CancellationToken.None);
        var manufacturerData = new Dictionary<byte, byte[]> { [0xFF] = [0xF0, 0xFF, 0x01, 0x02] };

        callback!(new ScanResult("Hub", "AA", manufacturerData));
        callback(new ScanResult("Hub", "AA", manufacturerData));
        callback(new ScanResult("Other", "BB", manufacturerData));
        _buffers.Time.Advance(TimeSpan.FromSeconds(2));
        callback(new ScanResult("Hub", "AA", manufacturerData));

        forwarded.Should().Be(4);
        var entries = Entries();
        entries.Should().HaveCount(3);
        entries[0].Should().Match<BleTrafficEntry>(e => e.Kind == BleKind.ScanResult && e.ManufacturerId == 0xFFF0 && e.Detail == "Hub");
        entries[0].Data.Should().Equal(1, 2);
    }

    [Fact]
    public async Task DelegatedQueries_ArePassedThrough()
    {
        _inner.Setup(s => s.IsBluetoothOnAsync()).ReturnsAsync(true);
        _inner.Setup(s => s.IsBluetoothLESupportedAsync()).ReturnsAsync(true);
        _inner.Setup(s => s.IsBluetoothLEAdvertisingSupportedAsync()).ReturnsAsync(false);

        (await _service.IsBluetoothOnAsync()).Should().BeTrue();
        (await _service.IsBluetoothLESupportedAsync()).Should().BeTrue();
        (await _service.IsBluetoothLEAdvertisingSupportedAsync()).Should().BeFalse();
    }

    [Fact]
    public void BleTrafficBuffer_LongPayload_IsTruncatedToLimit()
    {
        _buffers.Ble.Record("AA", BleDirection.Tx, BleKind.Write, new byte[1000]);

        var entry = Entries().Single();
        entry.Data.Should().HaveCount(BleTrafficBuffer.MaxDataBytes);
        entry.Length.Should().Be(1000);
    }

    [Fact]
    public async Task Write_NullCharacteristic_ReturnsInnerResultAndRecordsWithoutUuid()
    {
        // the WinUI device returns false for a missing characteristic
        _device.Setup(d => d.WriteNoResponseAsync(null!, It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var device = await GetDeviceAsync();

        var ok = await device.WriteNoResponseAsync(null!, [1], CancellationToken.None);

        ok.Should().BeFalse();
        Entries().Single().Should().Match<BleTrafficEntry>(e => e.Characteristic == null && !e.Ok);
    }

    [Fact]
    public async Task Write_NullCharacteristic_InnerException_IsRethrownUnchanged()
    {
        var exception = new InvalidOperationException("gatt failed");
        _device.Setup(d => d.WriteAsync(null!, It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ThrowsAsync(exception);
        var device = await GetDeviceAsync();

        var act = () => device.WriteAsync(null!, [1], CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(exception);
        Entries().Single().Should().Match<BleTrafficEntry>(e => e.Characteristic == null && !e.Ok && e.Error == "gatt failed");
    }

    [Fact]
    public async Task Read_NullCharacteristic_ReturnsInnerResult()
    {
        _device.Setup(d => d.ReadAsync(null!, It.IsAny<CancellationToken>())).ReturnsAsync((byte[]?)null);
        var device = await GetDeviceAsync();

        (await device.ReadAsync(null!, CancellationToken.None)).Should().BeNull();

        Entries().Single().Should().Match<BleTrafficEntry>(e => e.Characteristic == null && !e.Ok);
    }

    [Fact]
    public async Task Read_NullCharacteristic_InnerException_IsRethrownUnchanged()
    {
        var exception = new InvalidOperationException("gatt failed");
        _device.Setup(d => d.ReadAsync(null!, It.IsAny<CancellationToken>())).ThrowsAsync(exception);
        var device = await GetDeviceAsync();

        var act = () => device.ReadAsync(null!, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(exception);
    }
}
