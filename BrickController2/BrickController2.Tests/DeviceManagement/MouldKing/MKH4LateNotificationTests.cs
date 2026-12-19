// Tests that the guarded BLE device only forwards notifications of the current connect attempt, so a late
// notification of an old (still established) connection cannot disturb a reconnect.

using BrickController2.DeviceManagement.MouldKing;
using BrickController2.PlatformServices.BluetoothLE;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Reconnect scenario for <see cref="MKControlPlusGuardedBleDevice"/>.
/// </summary>
public class MKH4LateNotificationTests
{
    [Fact]
    public async Task Notification_OfOlderEstablishedAttempt_IsNotForwardedAfterReconnectStarted()
    {
        // the inner device remembers the notification callback of every connect call
        var callbacks = new List<Action<Guid, byte[]?>>();
        var inner = new Mock<IBluetoothLEDevice>();
        inner.Setup(d => d.ConnectAndDiscoverServicesAsync(It.IsAny<bool>(), It.IsAny<Action<Guid, byte[]?>>(), It.IsAny<Action<IBluetoothLEDevice>>(), It.IsAny<CancellationToken>()))
            .Callback<bool, Action<Guid, byte[]?>, Action<IBluetoothLEDevice>, CancellationToken>((_, changed, _, _) => callbacks.Add(changed))
            .ReturnsAsync((IEnumerable<IGattService>?)null);

        var guard = new MKControlPlusLinkGuard();
        var device = new MKControlPlusGuardedBleDevice(inner.Object, guard);
        var forwarded = new List<(int Connection, byte[]? Data)>();

        // connection 1 is established
        var first = guard.BeginAttempt(CancellationToken.None, null, TimeProvider.System);
        await device.ConnectAndDiscoverServicesAsync(false, (_, data) => forwarded.Add((1, data)), _ => { }, CancellationToken.None);
        Assert.True(first.TryEstablish());

        // the reconnect starts: new attempt, the old one is not retired
        var second = guard.BeginAttempt(CancellationToken.None, null, TimeProvider.System);
        await device.ConnectAndDiscoverServicesAsync(false, (_, data) => forwarded.Add((2, data)), _ => { }, CancellationToken.None);

        // a late notification of connection 1 arrives, then a regular one of connection 2
        callbacks[0](Guid.Empty, [0x01]);
        callbacks[1](Guid.Empty, [0x02]);

        Assert.Single(forwarded);
        Assert.Equal(2, forwarded[0].Connection);
        first.Dispose();
        second.Dispose();
    }
}
