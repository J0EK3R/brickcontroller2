// Tests of the read-only status of the advertising shaper (IAdvertisingShaperDiagnostics).

using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// The status counts streams and sets per kind and reports the set limit once a start failed. Uses the harness of
/// <see cref="AdvertisingShaperTests"/>.
/// </summary>
public partial class AdvertisingShaperTests
{
    [Fact]
    public void Status_OfAnIdleShaper_IsEmptyWithUnknownLimit()
    {
        using Harness h = new();

        AdvertisingShaperStatus status = ((IAdvertisingShaperDiagnostics)h.Shaper).GetStatus();

        status.Should().Be(new AdvertisingShaperStatus(0, 0, 0, null, false, false, new AdvertisingShaperOptions().MaxSets, 120));
    }

    [Fact]
    public async Task Status_CountsStreamsAndSetsPerKind()
    {
        using Harness h = new();

        await h.StartStreamAsync(1);
        await StartRev2Async(h, 2);

        AdvertisingShaperStatus status = h.Shaper.GetStatus();
        status.Streams.Should().Be(2);
        status.NonConnectableSets.Should().Be(1);
        status.ConnectableSets.Should().Be(1);
        status.Multiplexing.Should().BeFalse();
    }

    [Fact]
    public async Task Status_ReportsTheLimitAfterAFailedStartAndMultiplexing()
    {
        using Harness h = new() { Limit = 1 };

        await h.StartStreamAsync(1);
        await h.StartStreamAsync(2);
        h.Time.AdvanceMs(500);
        await h.SettleAsync();

        AdvertisingShaperStatus status = h.Shaper.GetStatus();
        status.Streams.Should().Be(2);
        status.NonConnectableSets.Should().Be(1);
        status.SetLimit.Should().Be(1);
        status.Multiplexing.Should().BeTrue();
    }
}
