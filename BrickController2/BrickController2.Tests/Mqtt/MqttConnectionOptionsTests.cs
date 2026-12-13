using System;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Broker address forms and the mapping of the settings to connection options.
/// </summary>
public class MqttConnectionOptionsTests
{
    [Theory]
    [InlineData("broker", false, "broker", 1883, false, false)]
    [InlineData("broker", true, "broker", 8883, false, false)]
    [InlineData("broker:1884", false, "broker", 1884, false, false)]
    [InlineData("192.168.1.5:1883", false, "192.168.1.5", 1883, false, false)]
    [InlineData("[::1]:1884", false, "::1", 1884, false, false)]
    [InlineData("[::1]", false, "::1", 1883, false, false)]
    [InlineData("fe80::1", false, "fe80::1", 1883, false, false)]
    [InlineData("ws://broker/mqtt", false, "broker", 80, true, false)]
    [InlineData("ws://broker:9001/mqtt", false, "broker", 9001, true, false)]
    [InlineData("wss://broker/mqtt", false, "broker", 443, true, true)]
    [InlineData("  broker  ", false, "broker", 1883, false, false)]
    public void TryParse_AcceptsTheDocumentedForms(string text, bool tls, string host, int port, bool webSocket, bool impliesTls)
    {
        MqttBrokerAddress.TryParse(text, tls, out var address).Should().BeTrue();

        address.Host.Should().Be(host);
        address.Port.Should().Be(port);
        address.IsWebSocket.Should().Be(webSocket);
        address.ImpliesTls.Should().Be(impliesTls);
        (address.Uri is not null).Should().Be(webSocket);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("broker:0")]
    [InlineData("broker:70000")]
    [InlineData("broker:abc")]
    [InlineData("[::1")]
    [InlineData(":1883")]
    [InlineData("bro ker")]
    [InlineData("http://broker")]
    [InlineData("broker/path")]
    public void TryParse_RejectsInvalidText(string? text)
        => MqttBrokerAddress.TryParse(text, false, out _).Should().BeFalse();

    private static (MqttSettings Settings, MqttTopics Topics) Create(Action<MqttSettings> configure)
    {
        var settings = new MqttSettings(new MemoryPreferences(), new FakeMqttEnvironment());
        configure(settings);
        var topics = new MqttTopics();
        topics.SetPrefix("bc2/test");
        return (settings, topics);
    }

    [Fact]
    public void Create_SetsLastWillKeepAliveAndClientId()
    {
        var (settings, topics) = Create(s => s.Broker = "broker");

        MqttConnectionOptionsFactory.TryCreate(settings, null, topics, out var options, out _).Should().BeTrue();

        options.WillTopic.Should().Be("bc2/test/status");
        options.WillPayload.Should().Be("offline");
        options.KeepAlive.Should().Be(TimeSpan.FromSeconds(30));
        options.ClientId.Should().StartWith("bc2-").And.HaveLength(12);
        options.UseTls.Should().BeFalse();
        options.User.Should().BeNull();
        options.Password.Should().BeNull();
    }

    [Fact]
    public void Create_PasswordIsOnlyUsedTogetherWithAUser()
    {
        var (anonymous, topics) = Create(s => s.Broker = "broker");
        MqttConnectionOptionsFactory.TryCreate(anonymous, "secret", topics, out var noUser, out _);
        noUser.Password.Should().BeNull();

        var (withUser, _) = Create(s => { s.Broker = "broker"; s.User = "bc2"; });
        MqttConnectionOptionsFactory.TryCreate(withUser, "secret", topics, out var options, out _);
        options.User.Should().Be("bc2");
        options.Password.Should().Be("secret");
    }

    [Theory]
    [InlineData(MqttTlsMode.Off, false, false, 1883)]
    [InlineData(MqttTlsMode.On, true, false, 8883)]
    [InlineData(MqttTlsMode.AcceptAnyCertificate, true, true, 8883)]
    public void Create_MapsTheTlsModes(MqttTlsMode mode, bool useTls, bool acceptAny, int port)
    {
        var (settings, topics) = Create(s => { s.Broker = "broker"; s.Tls = mode; });

        MqttConnectionOptionsFactory.TryCreate(settings, null, topics, out var options, out _);

        options.UseTls.Should().Be(useTls);
        options.AcceptAnyCertificate.Should().Be(acceptAny);
        options.Address.Port.Should().Be(port);
    }

    [Fact]
    public void Create_WssImpliesTlsEvenWhenTheRowIsOff()
    {
        var (settings, topics) = Create(s => s.Broker = "wss://broker/mqtt");

        MqttConnectionOptionsFactory.TryCreate(settings, null, topics, out var options, out _);

        options.UseTls.Should().BeTrue();
        options.Address.IsWebSocket.Should().BeTrue();
    }

    [Theory]
    [InlineData("", "no broker configured")]
    [InlineData("bro ker", "invalid broker address")]
    public void Create_ReportsIncompleteSettings(string broker, string error)
    {
        var (settings, topics) = Create(s => s.Broker = broker);

        MqttConnectionOptionsFactory.TryCreate(settings, null, topics, out _, out var reason).Should().BeFalse();

        reason.Should().Be(error);
    }

    [Fact]
    public void Options_ToString_NeverContainsThePassword()
    {
        var (settings, topics) = Create(s => { s.Broker = "broker"; s.User = "bc2"; });
        MqttConnectionOptionsFactory.TryCreate(settings, "hunter2", topics, out var options, out _);

        options.ToString().Should().NotContain("hunter2");
    }
}
