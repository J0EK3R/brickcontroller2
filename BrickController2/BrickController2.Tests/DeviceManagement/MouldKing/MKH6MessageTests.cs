// Byte exact tests of the telegrams of the MKH6.0 hub (six ports), taken from the protocol document MKH6.0.md.
// The builders live in MKControlPlusBase and are shared with the MKH4.0.

using BrickController2.DeviceManagement.MouldKing;
using FluentAssertions;
using System.Linq;
using Xunit;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// Message builders of the six port hub (no hardware needed).
/// </summary>
public class MKH6MessageTests
{
    /// <summary>
    /// Flag digits of six ports with the limits disabled.
    /// </summary>
    private const string NoFlags = "000000";

    private static string SpeedMessage(int[] values) => MKH6.BuildMessage('4', MKH6.BuildSpeedPayload(values, NoFlags));

    [Fact]
    public void SpeedMessage_AllStop_Is35Characters()
    {
        var message = SpeedMessage(new int[MKH6.CHANNEL_COUNT]);

        message.Should().Be("T1E4000000000000000000000000000000W");
        message.Should().HaveLength(35);
    }

    [Fact]
    public void SpeedMessage_PortAFullForward()
    {
        SpeedMessage([0x7FFF, 0, 0, 0, 0, 0]).Should().Be("T1E407FFF0000000000000000000000000W");
    }

    [Fact]
    public void SpeedMessage_ReverseSetsBit15_PortFLast()
    {
        SpeedMessage([0, 0, 0, 0, 0, -0x7FFF]).Should().Be("T1E4" + new string('0', 25) + "0FFFF" + "W");
    }

    [Fact]
    public void PositionMessage_AllIdle_Is77Characters()
    {
        var idle = string.Concat(Enumerable.Repeat("800000000000", MKH6.CHANNEL_COUNT));

        var message = MKH6.BuildMessage('3', idle);

        message.Should().Be("T483800000000000800000000000800000000000800000000000800000000000800000000000W");
        message.Should().HaveLength(77);
    }

    [Fact]
    public void PositionPayload_TargetOnPortF_HasSixItems()
    {
        var payload = MKH6.BuildPositionPayload([null, null, null, null, null, 0x186A0], 1f);

        payload.Should().HaveLength(6 * 12);
        payload.Should().EndWith("FFFF" + "000186A0");
    }

    [Fact]
    public void LimitMessage_PortE_UsesMask10()
    {
        MKH6.BuildLimitMessage(4, -100000, 100000).Should().Be("T14910+000186A0-000186A0W");
    }

    [Fact]
    public void LimitMessage_PortF_UsesMask20()
    {
        MKH6.BuildLimitMessage(5, -100000, 100000).Should().StartWith("T14920");
    }

    [Fact]
    public void DisconnectMessage_IsT002W()
    {
        MKH6.BuildDisconnectMessage().Should().Be("T002W");
    }
}
