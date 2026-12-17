// Tests of the setting codec: strict parsing and the exact raw form.
using System;
using System.Text.Json.Nodes;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;
using BrickController2.Settings;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// <see cref="SettingCodec"/>: kinds, strict parsing, exact round trip of percent values.
/// </summary>
public class SettingCodecTests
{
    private static NamedSetting Make(object value) => new() { Name = "S", Value = value, DefaultValue = value };

    private static JsonNode Json(string text) => JsonNode.Parse(text)!;

    [Fact]
    public void KindOf_DetectsTheSupportedTypes()
    {
        SettingCodec.KindOf(Make(true)).Should().Be(SettingKind.Bool);
        SettingCodec.KindOf(Make(TestMode.Fast)).Should().Be(SettingKind.Enum);
        SettingCodec.KindOf(Make(new Percent(5))).Should().Be(SettingKind.Percent);
        SettingCodec.KindOf(Make(1.5)).Should().Be(SettingKind.Double);
        SettingCodec.KindOf(Make("text")).Should().Be(SettingKind.Other);
    }

    [Fact]
    public void Parse_Bool_NeedsAJsonBoolean()
    {
        SettingCodec.Parse(Make(true), Json("false")).Should().Be(false);
        foreach (var bad in new[] { "\"true\"", "1", "null" })
        {
            var act = () => SettingCodec.Parse(Make(true), Json(bad));
            act.Should().Throw<McpArgumentException>();
        }
    }

    [Fact]
    public void Parse_Enum_AcceptsNamesIgnoringCaseAndRejectsNumbers()
    {
        SettingCodec.Parse(Make(TestMode.Slow), Json("\"fast\"")).Should().Be(TestMode.Fast);

        foreach (var bad in new[] { "1", "\"1\"", "\"Turbo\"", "true" })
        {
            var act = () => SettingCodec.Parse(Make(TestMode.Slow), Json(bad));
            act.Should().Throw<McpArgumentException>().WithMessage("*Slow, Fast*");
        }
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("100.1")]
    [InlineData("\"63%\"")]
    [InlineData("\"50\"")]
    [InlineData("true")]
    [InlineData("1e400")]
    public void Parse_Percent_RejectsOutOfRangeAndNonNumbers(string json)
    {
        var act = () => SettingCodec.Parse(Make(new Percent(1)), Json(json));
        act.Should().Throw<McpArgumentException>();
    }

    [Fact]
    public void Parse_Percent_AcceptsTheBounds()
    {
        SettingCodec.Parse(Make(new Percent(1)), Json("0")).Should().Be(new Percent(0));
        SettingCodec.Parse(Make(new Percent(1)), Json("100")).Should().Be(new Percent(100));
    }

    [Fact]
    public void Parse_Double_NeedsAFiniteNumber()
    {
        SettingCodec.Parse(Make(1.5), Json("-7.25")).Should().Be(-7.25);
        var act = () => SettingCodec.Parse(Make(1.5), Json("\"1\""));
        act.Should().Throw<McpArgumentException>();
    }

    [Fact]
    public void Parse_UnsupportedType_IsRejectedWithTheSettingName()
    {
        var act = () => SettingCodec.Parse(Make("text"), Json("\"x\""));
        act.Should().Throw<McpArgumentException>().WithMessage("*'S'*");
    }

    [Fact]
    public void Raw_OfPercentIsTheShortestExactNumber_AndDisplayIsTheRoundedText()
    {
        SettingCodec.ToRaw(new Percent(62.5f))!.ToJsonString().Should().Be("62.5");
        SettingCodec.ToRaw(new Percent(62.3f))!.ToJsonString().Should().Be("62.3");
        SettingCodec.ToDisplay(new Percent(62.5f)).Should().Be("63%");
        SettingCodec.ToRaw(TestMode.Fast)!.ToJsonString().Should().Be("\"Fast\"");
        SettingCodec.ToRaw(true)!.ToJsonString().Should().Be("true");
        SettingCodec.ToRaw("text").Should().BeNull();
    }

    [Fact]
    public void Percent_RoundTripsBitIdentical_ForManyFloats()
    {
        var random = new Random(12345);
        for (var i = 0; i < 20000; i++)
        {
            // multiples of 0.1 and arbitrary floats, both as text (client) and as value (code)
            var value = i % 2 == 0 ? (float)Math.Round(random.NextDouble() * 100, 1) : (float)(random.NextDouble() * 100);
            var raw = SettingCodec.ToRaw(new Percent(value))!;

            var fromText = (Percent)SettingCodec.Parse(Make(new Percent(1)), JsonNode.Parse(raw.ToJsonString())!);
            var fromNode = (Percent)SettingCodec.Parse(Make(new Percent(1)), raw);

            BitConverter.SingleToInt32Bits(fromText.Value).Should().Be(BitConverter.SingleToInt32Bits(value));
            BitConverter.SingleToInt32Bits(fromNode.Value).Should().Be(BitConverter.SingleToInt32Bits(value));
        }
    }
}
