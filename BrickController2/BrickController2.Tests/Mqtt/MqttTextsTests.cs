// Tests of the MQTT module translator and its resource files (completeness, fallback, placeholders, status texts).
using System.Collections;
using System.Globalization;
using System.Linq;
using System.Resources;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Localization;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

public class MqttTextsTests
{
    private static MqttTexts For(string culture) => new(() => CultureInfo.GetCultureInfo(culture));

    [Theory]
    [InlineData("de", "MQTT-Broker")]
    [InlineData("hu", "MQTT broker")] // no Hungarian file: falls back to English
    [InlineData("", "MQTT broker")]
    public void Get_ReturnsTextOfTheCulture(string culture, string expected)
    {
        For(culture).Get("MQTT broker").Should().Be(expected);
    }

    [Fact]
    public void Get_UnknownKey_ReturnsTheKey()
    {
        For("de").Get("No such text").Should().Be("No such text");
    }

    [Theory]
    [InlineData("de", MqttState.Stopped, null, "")]
    [InlineData("de", MqttState.Connected, null, "Verbunden")]
    [InlineData("de", MqttState.Connecting, null, "Verbinde...")]
    [InlineData("de", MqttState.Reconnecting, null, "Verbinde erneut...")]
    [InlineData("de", MqttState.Reconnecting, "timeout", "Verbinde erneut... (timeout)")]
    [InlineData("de", MqttState.Error, "bad", "Fehler: bad")]
    [InlineData("hu", MqttState.Error, "bad", "Error: bad")]
    [InlineData("hu", MqttState.Reconnecting, "timeout", "Reconnecting... (timeout)")]
    public void StatusText_IsTranslated_AndEnglishText_MatchesTheModel(string culture, MqttState state, string? error, string expected)
    {
        var status = new MqttStatus(state, error);

        For(culture).StatusText(status).Should().Be(expected);
        For("hu").StatusText(status).Should().Be(status.Text); // English fallback equals the model text
    }

    [Fact]
    public void GermanFile_HasTheSameKeysAsTheNeutralFile_WithTheSamePlaceholders()
    {
        var manager = new ResourceManager(MqttTexts.ResourceBaseName, typeof(MqttTexts).Assembly);
        var neutral = manager.GetResourceSet(CultureInfo.InvariantCulture, true, true)!.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
        var german = manager.GetResourceSet(CultureInfo.GetCultureInfo("de"), true, false)!.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);

        german.Keys.Should().BeEquivalentTo(neutral.Keys);
        neutral.Values.Should().OnlyContain(v => v.Length > 0);
        german.Values.Should().OnlyContain(v => v.Length > 0);
        foreach (var (key, text) in neutral)
        {
            german[key].Contains("{0}").Should().Be(text.Contains("{0}"), key);
        }
    }
}
