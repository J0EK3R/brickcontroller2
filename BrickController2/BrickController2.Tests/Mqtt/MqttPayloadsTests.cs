using System;
using System.Collections.Generic;
using System.Text.Json;
using BrickController2.DeviceManagement;
using BrickController2.Mqtt.Publishing;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Payload formats: plain scalars and JSON composites.
/// </summary>
public class MqttPayloadsTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 13, 14, 5, 9, 123, TimeSpan.FromHours(1));

    [Fact]
    public void Timestamp_IsUtcIsoWithMilliseconds()
        => MqttPayloads.Timestamp(Time).Should().Be("2026-12-13T13:05:09.123Z");

    [Theory]
    [InlineData(7.4567, "7.457")]
    [InlineData(85d, "85")]
    [InlineData(0.5, "0.5")]
    [InlineData(-1d, "-1")]
    public void Number_UsesInvariantCultureWithAtMostThreeDecimals(double value, string expected)
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            MqttPayloads.Number(value).Should().Be(expected);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("7.45", "7.45")]
    [InlineData("85", "85")]
    [InlineData("8.12 / 7.9", "8.12")]
    [InlineData("-", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("n/a", "")]
    [InlineData("NaN", "")]
    public void Battery_ParsesTheFirstNumberOrClears(string? text, string expected)
        => MqttPayloads.Battery(text).Should().Be(expected);

    [Fact]
    public void AppInfo_HasTheDocumentedShape()
    {
        var json = JsonDocument.Parse(MqttPayloads.AppInfo("1.2.3", "windows", "bc2-1234abcd", Time, true)).RootElement;

        json.GetProperty("payloadVersion").GetInt32().Should().Be(1);
        json.GetProperty("app").GetString().Should().Be("BrickController2");
        json.GetProperty("version").GetString().Should().Be("1.2.3");
        json.GetProperty("platform").GetString().Should().Be("windows");
        json.GetProperty("clientId").GetString().Should().Be("bc2-1234abcd");
        json.GetProperty("started").GetString().Should().Be("2026-12-13T13:05:09.123Z");
        json.GetProperty("features").GetProperty("log").GetBoolean().Should().BeTrue();
        json.GetProperty("features").GetProperty("values").GetBoolean().Should().BeFalse();
        json.GetProperty("features").GetProperty("control").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void DeviceList_AndDeviceInfo_ContainTheContractFields()
    {
        var device = new TestDevice("AA:BB:CC:DD:EE:FF", channels: 4, name: "Crane", type: DeviceType.MK6);
        device.Set("BatteryVoltage", "7.4");

        var list = JsonDocument.Parse(MqttPayloads.DeviceList(new List<Device> { device })).RootElement.GetProperty("devices")[0];
        list.GetProperty("tid").GetString().Should().Be("mk6_aabbccddeeff");
        list.GetProperty("id").GetString().Should().Be("MK6#AA:BB:CC:DD:EE:FF");
        list.GetProperty("name").GetString().Should().Be("Crane");
        list.GetProperty("type").GetString().Should().Be("MK6");

        var info = JsonDocument.Parse(MqttPayloads.DeviceInfo(device)).RootElement;
        info.GetProperty("id").GetString().Should().Be("MK6#AA:BB:CC:DD:EE:FF");
        info.GetProperty("address").GetString().Should().Be("AA:BB:CC:DD:EE:FF");
        info.GetProperty("channels").GetInt32().Should().Be(4);
        info.GetProperty("batteryUnit").GetString().Should().Be("V");
        info.GetProperty("supportsMacros").GetBoolean().Should().BeFalse();
        info.TryGetProperty("outputLevel", out _).Should().BeTrue();
        info.TryGetProperty("outputLevels", out _).Should().BeTrue();
        info.TryGetProperty("firmware", out _).Should().BeTrue();
        info.TryGetProperty("hardware", out _).Should().BeTrue();
    }

    [Fact]
    public void EmptyList_IsAnEmptyArray()
        => MqttPayloads.DeviceList([]).Should().Be("{\"devices\":[]}");

    [Fact]
    public void LogLine_HasTheDocumentedShape_AndNoStackTrace()
    {
        Exception exception;
        try
        {
            throw new InvalidOperationException("boom");
        }
        catch (Exception ex)
        {
            exception = ex;
        }

        var json = JsonDocument.Parse(MqttPayloads.LogLine(Time, "error", "log", "failed", exception)).RootElement;

        json.GetProperty("ts").GetString().Should().Be("2026-12-13T13:05:09.123Z");
        json.GetProperty("level").GetString().Should().Be("error");
        json.GetProperty("source").GetString().Should().Be("log");
        json.GetProperty("message").GetString().Should().Be("failed");
        json.GetProperty("exception").GetString().Should().Be("InvalidOperationException: boom");
    }

    [Fact]
    public void LogLine_WithoutException_HasNull()
        => JsonDocument.Parse(MqttPayloads.LogLine(Time, "info", "x", "m", null)).RootElement.GetProperty("exception").ValueKind.Should().Be(JsonValueKind.Null);

    [Fact]
    public void LogLine_CutsLongMessages_AndDoesNotSplitSurrogatePairs()
    {
        var message = new string('a', MqttPayloads.MaxLogMessageLength - 1) + "\U0001F600" + "tail";

        var json = JsonDocument.Parse(MqttPayloads.LogLine(Time, "info", "x", message, null)).RootElement;

        json.GetProperty("message").GetString()!.Length.Should().Be(MqttPayloads.MaxLogMessageLength - 1);
    }

    [Fact]
    public void LogLine_KeepsNonAsciiReadable()
        => MqttPayloads.LogLine(Time, "info", "x", "Größe", null).Should().Contain("Größe");

    [Theory]
    [InlineData(LogLevel.Trace, "debug", 0)]
    [InlineData(LogLevel.Debug, "debug", 0)]
    [InlineData(LogLevel.Information, "info", 0)]
    [InlineData(LogLevel.Warning, "warn", 1)]
    [InlineData(LogLevel.Error, "error", 1)]
    [InlineData(LogLevel.Critical, "error", 1)]
    public void LevelNameAndQos_FollowTheContract(LogLevel level, string name, int qos)
    {
        MqttPayloads.LevelName(level).Should().Be(name);
        MqttPayloads.LogQos(level).Should().Be(qos);
    }

    [Fact]
    public void Status_IsPlainText()
    {
        MqttPayloads.Status(true).Should().Be("online");
        MqttPayloads.Status(false).Should().Be("offline");
    }
}
