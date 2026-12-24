// BlueZClient against a private message bus daemon (no BlueZ): proves connect, call and error handling work.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using BrickController2.Linux.BlueZ;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

public class BlueZClientBusTests
{
    /// <summary>
    /// Starts a private session bus and returns its address and process, or null when dbus-daemon is not installed.
    /// </summary>
    private static (string Address, Process Daemon)? StartBus()
    {
        try
        {
            var info = new ProcessStartInfo("dbus-daemon", "--session --nofork --print-address=1")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            var process = Process.Start(info)!;
            var address = process.StandardOutput.ReadLine();
            return string.IsNullOrWhiteSpace(address) ? null : (address.Trim(), process);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [Fact]
    public async Task AdapterIsMissingOnABusWithoutBlueZ()
    {
        if (StartBus() is not { } bus)
        {
            Assert.Skip("dbus-daemon is not installed");
            return;
        }

        try
        {
            await using var client = new BlueZClient("hci0", bus.Address);

            (await client.AdapterExistsAsync()).Should().BeFalse();
            (await client.AdapterExistsAsync()).Should().BeFalse("a second call must not hang or throw");
        }
        finally
        {
            bus.Daemon.Kill();
            bus.Daemon.Dispose();
        }
    }

    [Fact]
    public async Task UnreachableBusMeansNoAdapterInsteadOfAnException()
    {
        await using var client = new BlueZClient("hci0", "unix:path=" + Path.Combine(Path.GetTempPath(), "bc2-no-such-bus-" + Guid.NewGuid().ToString("N")));

        (await client.AdapterExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task CallsToAMissingServiceFailInsteadOfHanging()
    {
        if (StartBus() is not { } bus)
        {
            Assert.Skip("dbus-daemon is not installed");
            return;
        }

        try
        {
            await using var client = new BlueZClient("hci0", bus.Address);

            var act = () => client.IsPoweredAsync();

            // the exact type depends on the bus (error reply or closed connection); it must fail, not hang
            await act.Should().ThrowAsync<Exception>();
        }
        finally
        {
            bus.Daemon.Kill();
            bus.Daemon.Dispose();
        }
    }
}
