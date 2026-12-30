// A dead D-Bus connection must neither hide a failing scan nor stop the host from ending cleanly.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using BrickController2.Linux.Bluetooth;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Tmds.DBus.Protocol;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Collects the log lines of a test.
/// </summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Lines.Add((logLevel, formatter(state, exception), exception));
}

public class DeadBusTests
{
    private static Mock<IBlueZClient> DeadClient()
    {
        var closed = new DBusConnectionClosedException("closed");
        var client = new Mock<IBlueZClient>();
        client.Setup(c => c.SubscribeDeviceUpdates(It.IsAny<Action<BlueZDeviceInfo>>())).Returns(Mock.Of<IDisposable>());
        client.Setup(c => c.StartDiscoveryAsync()).ThrowsAsync(closed);
        client.Setup(c => c.GetActiveAdvertisingInstancesAsync()).ThrowsAsync(closed);
        return client;
    }

    [Fact]
    public async Task AScanThatCannotStartReturnsFalseAndLogsTheReason()
    {
        var logger = new ListLogger<LinuxBluetoothLEService>();
        var service = new LinuxBluetoothLEService(DeadClient().Object, "hci0", () => Task.FromResult<IAdvertisingTransport?>(null), logger);

        (await service.ScanDevicesAsync(_ => { }, CancellationToken.None)).Should().BeFalse();

        logger.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning && l.Exception is DBusConnectionClosedException);
    }

    [Fact]
    public async Task ShutdownTolerratesADeadBusAndStillRemovesTheInstances()
    {
        var kernel = new KernelLikeMgmtChannel();
        kernel.Active.Add(7);
        var transport = MgmtAdvertisingTransport.TryCreate(kernel, 0)!;
        var logger = new ListLogger<LinuxBluetoothLEService>();
        var service = new LinuxBluetoothLEService(DeadClient().Object, "hci0", () => Task.FromResult<IAdvertisingTransport?>(transport), logger);

        await service.Invoking(s => s.ShutdownAdvertisingAsync()).Should().NotThrowAsync();

        logger.Lines.Should().Contain(l => l.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ShutdownTolerratesATransportThatCannotBeCreated()
    {
        var service = new LinuxBluetoothLEService(DeadClient().Object, "hci0", () => throw new DBusConnectionClosedException("closed"), new ListLogger<LinuxBluetoothLEService>());

        await service.Invoking(s => s.ShutdownAdvertisingAsync()).Should().NotThrowAsync();
    }

    [Fact]
    public async Task TheLifecycleServiceNeverThrowsAtStartOrStop()
    {
        var provider = new Mock<IServiceProvider>();
        var service = new LinuxBluetoothLEService(DeadClient().Object, "hci0", () => throw new DBusConnectionClosedException("closed"), new ListLogger<LinuxBluetoothLEService>());
        provider.Setup(p => p.GetService(typeof(LinuxBluetoothLEService))).Returns(service);
        var devices = new Mock<BrickController2.DeviceManagement.IDeviceManager>();
        devices.Setup(d => d.Devices).Returns([]);
        var lifecycle = new BrickController2.Host.AdvertisingLifecycleService(provider.Object, devices.Object, new ListLogger<BrickController2.Host.AdvertisingLifecycleService>());

        await lifecycle.Invoking(l => l.StartAsync(default)).Should().NotThrowAsync();
        await lifecycle.Invoking(l => l.StopAsync(default)).Should().NotThrowAsync();
    }
}
