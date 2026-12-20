using System;
using System.Linq;
using System.Text;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Raw;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Grammar, allow/deny list, classification and message framing of the T...W protocol.
/// </summary>
public class ControlRawTests
{
    private const string Drive = "T14407FFF000000000000000W";
    private const string Stop = "T14400000000000000000000W";
    private static readonly string Position = "T303" + new string('0', 48) + "W";
    private readonly TwProfile _profile = new();

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private RawPolicyException Rejects(byte[] payload) => Assert.Throws<RawPolicyException>(() => _profile.Validate(payload));

    [Theory]
    [InlineData("T00EW", 'E')]
    [InlineData("T041AABBW", '1')]
    [InlineData("T00CW", 'C')]
    [InlineData("T006W", '6')]
    [InlineData("T01F1W", 'F')]
    [InlineData("T02A01W", 'A')]
    [InlineData("T0280FW", '8')]
    [InlineData("T00BW", 'B')]
    [InlineData("T02bFFW", 'b')]
    [InlineData(Drive, '4')]
    public void Validate_AcceptsWellFormedAllowedMessages(string text, char command)
    {
        var messages = _profile.Validate(Ascii(text));

        messages.Should().ContainSingle().Which.Command.Should().Be(command);
    }

    [Fact]
    public void Validate_PositionMessageIsAPositionMessage()
    {
        _profile.Validate(Ascii(Position)).Single().Kind.Should().Be(RawKind.Position);
    }

    [Theory]
    [InlineData(Drive, RawKind.Drive)]
    [InlineData(Stop, RawKind.Stop)]
    [InlineData("T00EW", RawKind.Query)]
    [InlineData("T00CW", RawKind.Query)]
    [InlineData("T14480000000000000000000W", RawKind.Stop)]
    [InlineData("T14400000000000000000001W", RawKind.Drive)]
    public void Validate_ClassifiesDriveStopAndQuery(string text, RawKind kind)
    {
        _profile.Validate(Ascii(text)).Single().Kind.Should().Be(kind);
    }

    [Fact]
    public void Validate_StopTelegramOfTheProfileIsAStopMessage()
    {
        _profile.Validate(_profile.StopTelegram).Single().Kind.Should().Be(RawKind.Stop);
    }

    [Fact]
    public void Validate_AckByteIsTheOnlyNonTelegramContent()
    {
        _profile.Validate([0x01]).Single().Kind.Should().Be(RawKind.Query);
        Rejects([0x01, 0x01]).Code.Should().Be("malformed_telegram");
    }

    [Theory]
    [InlineData("T00DW")]
    [InlineData("T00CWT00DW")]
    [InlineData("T00DWT00CW")]
    [InlineData("T00EWT00EWT00DW")]
    [InlineData("T00D")]
    [InlineData("T05D12345W")]
    [InlineData("xxT00DWyy")]
    public void Validate_FirmwareUpdateCommandIsDeniedInEveryEmbedding(string text)
    {
        var error = Rejects(Ascii(text));

        error.Code.Should().BeOneOf("denied_command", "malformed_telegram");
        if (text.Contains("T00DW"))
        {
            error.Code.Should().Be("denied_command");
        }
    }

    [Theory]
    [InlineData("54 30 30 44 57")]
    [InlineData("0x54 0x30 0x30 0x44 0x57")]
    [InlineData("54:30:30:44:57")]
    [InlineData("5430304457")]
    [InlineData("54,30,30,44,57")]
    public void Hex_FormOfTheFirmwareUpdateCommandIsDenied(string hex)
    {
        var payload = RawPayload.FromHex(hex);

        Rejects(payload).Code.Should().Be("denied_command");
    }

    [Theory]
    [InlineData("T155" + "000000000000000000000W")]
    [InlineData("T0Ba01+00000000W")]
    [InlineData("T002W")]
    [InlineData("T00ZW")]
    [InlineData("T00dW")]
    public void Validate_DeniesConfigWriteCounterWriteSessionEndAndUnknownCommands(string text)
    {
        Rejects(Ascii(text)).Code.Should().Be("denied_command");
    }

    [Theory]
    [InlineData("T00")]
    [InlineData("DW")]
    [InlineData("W")]
    [InlineData("")]
    [InlineData("T00EWx")]
    [InlineData("T00E")]
    [InlineData("T07EW")]
    [InlineData("T02bffW")]
    [InlineData("t00EW")]
    [InlineData("T0eEW")]
    [InlineData("T14400")]
    [InlineData("T00EW T00EW")]
    public void Validate_RejectsMalformedAndSplitTelegrams(string text)
    {
        Rejects(Ascii(text)).Code.Should().Be("malformed_telegram");
    }

    [Fact]
    public void Validate_RejectsWrongPayloadLengthForDriveCommands()
    {
        Rejects(Ascii("T0F4" + new string('0', 15) + "W")).Code.Should().Be("malformed_telegram");
        Rejects(Ascii("T0F3" + new string('0', 15) + "W")).Code.Should().Be("malformed_telegram");
    }

    [Fact]
    public void Validate_RejectsNonAsciiBytes()
    {
        Rejects([(byte)'T', (byte)'0', (byte)'0', 0xC3, (byte)'W']).Code.Should().Be("denied_command");
        Rejects(RawPayload.FromHex("54 30 30 45 57 80")).Code.Should().Be("malformed_telegram");
    }

    [Fact]
    public void Validate_EnforcesTheSizeAndMessageLimits()
    {
        _profile.Validate(Ascii(string.Concat(Enumerable.Repeat("T00EW", 4)))).Should().HaveCount(4);
        Rejects(Ascii(string.Concat(Enumerable.Repeat("T00EW", 5)))).Code.Should().Be("payload_too_large");
        Rejects(new byte[129]).Code.Should().Be("payload_too_large");
        Assert.Throws<RawPolicyException>(() => RawPayload.FromAscii(new string('T', 129))).Code.Should().Be("payload_too_large");
        Assert.Throws<RawPolicyException>(() => RawPayload.FromHex(string.Concat(Enumerable.Repeat("54", 129)))).Code.Should().Be("payload_too_large");
    }

    [Theory]
    [InlineData("5")]
    [InlineData("5G")]
    [InlineData("zz zz")]
    public void Hex_RejectsOddLengthAndNonHexDigits(string hex)
    {
        Assert.Throws<RawPolicyException>(() => RawPayload.FromHex(hex)).Code.Should().Be("malformed_telegram");
    }

    [Fact]
    public void Ascii_RejectsControlCharactersExceptTheSingleAck()
    {
        Assert.Throws<RawPolicyException>(() => RawPayload.FromAscii("T00EW\n")).Code.Should().Be("malformed_telegram");
        RawPayload.FromAscii("\u0001").Should().Equal([1]);
    }

    [Fact]
    public void Framer_ReassemblesTwentyPlusFiveChunks()
    {
        var framer = new TelegramFramer(new ControlClock(), TimeSpan.FromMilliseconds(500));
        var bytes = Ascii(Drive);

        framer.Feed(bytes[..20]);
        framer.IsMidMessage.Should().BeTrue();
        framer.LastDrive.Should().BeNull();
        framer.Feed(bytes[20..]);

        framer.IsMidMessage.Should().BeFalse();
        framer.LastDrive!.Ascii.Should().Be(Drive);
        framer.LastDrive.Command.Should().Be('4');
    }

    [Fact]
    public void Framer_ReassemblesTwentyTwentyThirteenChunksOfThePositionMessage()
    {
        var framer = new TelegramFramer(new ControlClock(), TimeSpan.FromMilliseconds(500));
        var bytes = Ascii(Position);

        framer.Feed(bytes[..20]);
        framer.Feed(bytes[20..40]);
        framer.Feed(bytes[40..]);

        framer.LastDrive!.Ascii.Should().Be(Position);
        framer.LastDrive.Command.Should().Be('3');
    }

    [Fact]
    public void Framer_AckAndHeartbeatNeverReplaceTheLastDriveMessage()
    {
        var framer = new TelegramFramer(new ControlClock(), TimeSpan.FromMilliseconds(500));
        framer.Feed(Ascii(Drive));

        framer.Feed([0x01]);
        framer.Feed(Ascii("T00CW"));

        framer.LastDrive!.Ascii.Should().Be(Drive);
        framer.LastMessage!.Ascii.Should().Be("T00CW");
    }

    [Fact]
    public void Framer_ToleratesAckBetweenChunksAndGarbageBeforeStart()
    {
        var framer = new TelegramFramer(new ControlClock(), TimeSpan.FromMilliseconds(500));
        var bytes = Ascii(Drive);

        framer.Feed([0x01, (byte)'x', (byte)'y']);
        framer.Feed(bytes[..20]);
        framer.Feed([0x01]);
        framer.Feed(bytes[20..]);

        framer.LastDrive!.Ascii.Should().Be(Drive);
    }

    [Fact]
    public void Framer_NewStartDiscardsAnUnfinishedMessage()
    {
        var framer = new TelegramFramer(new ControlClock(), TimeSpan.FromMilliseconds(500));
        framer.Feed(Ascii("T1440000"));

        framer.Feed(Ascii("T00EW"));

        framer.IsMidMessage.Should().BeFalse();
        framer.LastMessage!.Ascii.Should().Be("T00EW");
        framer.LastDrive.Should().BeNull();
    }

    [Fact]
    public void Framer_UnfinishedMessageBecomesStaleAndNoLongerBlocks()
    {
        var clock = new ControlClock();
        var framer = new TelegramFramer(clock, TimeSpan.FromMilliseconds(500));
        framer.Feed(Ascii("T1440000"));

        clock.Advance(TimeSpan.FromMilliseconds(499));
        framer.IsMidMessage.Should().BeTrue();
        clock.Advance(TimeSpan.FromMilliseconds(2));

        framer.IsMidMessage.Should().BeFalse();
    }

    [Fact]
    public void Framer_ResetForgetsEverything()
    {
        var framer = new TelegramFramer(new ControlClock(), TimeSpan.FromMilliseconds(500));
        framer.Feed(Ascii(Drive));

        framer.Reset();

        framer.LastDrive.Should().BeNull();
        framer.LastMessage.Should().BeNull();
    }

    [Fact]
    public void Profiles_AreFoundByDeviceTypeName()
    {
        RawProfiles.Find("MKH4").Should().BeOfType<TwProfile>();
        RawProfiles.Find("SBrick").Should().BeNull();
    }

    // ---- six port profile of the MKH6 hub ----

    private const string Mkh6Stop = "T1E4000000000000000000000000000000W";
    private const string Mkh6Drive = "T1E407FFF0000000000000000000000000W";
    private static readonly string Mkh6Position = "T483" + new string('0', 72) + "W";

    private static IRawProfile Mkh6 => RawProfiles.Find("MKH6")!;

    [Fact]
    public void Mkh6Profile_IsFoundAndHasSixPortStopTelegram()
    {
        Mkh6.Should().BeOfType<TwProfile>();
        Encoding.ASCII.GetString(Mkh6.StopTelegram).Should().Be(Mkh6Stop).And.HaveLength(35);
    }

    [Fact]
    public void Mkh4Profile_StopTelegramIsUnchanged()
    {
        Encoding.ASCII.GetString(_profile.StopTelegram).Should().Be(Stop);
        _profile.DeviceTypeName.Should().Be("MKH4");
    }

    [Theory]
    [InlineData(Mkh6Stop, RawKind.Stop)]
    [InlineData(Mkh6Drive, RawKind.Drive)]
    [InlineData("T1E4000000000000000000000000000001W", RawKind.Drive)]
    [InlineData("T00BW", RawKind.Query)]
    public void Mkh6Profile_ClassifiesDriveStopAndQuery(string text, RawKind kind)
    {
        Mkh6.Validate(Ascii(text)).Single().Kind.Should().Be(kind);
    }

    [Fact]
    public void Mkh6Profile_PositionMessageWith72CharactersIsADriveMessage()
    {
        Mkh6.Validate(Ascii(Mkh6Position)).Single().Kind.Should().Be(RawKind.Position);
    }

    [Fact]
    public void Mkh6Profile_RejectsTheFourPortMessages()
    {
        Assert.Throws<RawPolicyException>(() => Mkh6.Validate(Ascii(Stop))).Code.Should().Be(ControlErrors.MalformedTelegram);
        Assert.Throws<RawPolicyException>(() => Mkh6.Validate(Ascii(Position))).Code.Should().Be(ControlErrors.MalformedTelegram);
    }

    [Fact]
    public void Mkh4Profile_RejectsTheSixPortMessages()
    {
        Rejects(Ascii(Mkh6Stop)).Code.Should().Be(ControlErrors.MalformedTelegram);
        Rejects(Ascii(Mkh6Position)).Code.Should().Be(ControlErrors.MalformedTelegram);
    }

    [Theory]
    [InlineData("T00DW")]
    [InlineData("T0250AW")]
    [InlineData("T0Aa00W")]
    [InlineData("T002W")]
    public void Mkh6Profile_KeepsTheDenylist(string text)
    {
        Assert.Throws<RawPolicyException>(() => Mkh6.Validate(Ascii(text))).Code.Should().Be(ControlErrors.DeniedCommand);
    }
}
