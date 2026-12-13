using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Defaults and persistence of <see cref="MqttSettings"/>.
/// </summary>
public class MqttSettingsTests
{
    private static MqttSettings Create(MemoryPreferences? preferences = null) => new(preferences ?? new MemoryPreferences(), new FakeMqttEnvironment());

    [Fact]
    public void Defaults_AreOffAndSafe()
    {
        var settings = Create();

        settings.Enabled.Should().BeFalse();
        settings.Broker.Should().BeEmpty();
        settings.Tls.Should().Be(MqttTlsMode.Off);
        settings.User.Should().BeEmpty();
        settings.LogLevel.Should().Be(MqttLogLevelSetting.Warning);
        settings.TopicPrefix.Should().Be("bc2/desktop-4f2a");
    }

    [Fact]
    public void Values_ArePersistedInThePreferences()
    {
        var preferences = new MemoryPreferences();
        var first = Create(preferences);
        first.Enabled = true;
        first.Broker = "  broker:1884 ";
        first.Tls = MqttTlsMode.AcceptAnyCertificate;
        first.User = "bc2";
        first.LogLevel = MqttLogLevelSetting.Debug;
        first.TopicPrefix = "home/lego/";

        var second = Create(preferences);

        second.Enabled.Should().BeTrue();
        second.Broker.Should().Be("broker:1884");
        second.Tls.Should().Be(MqttTlsMode.AcceptAnyCertificate);
        second.User.Should().Be("bc2");
        second.LogLevel.Should().Be(MqttLogLevelSetting.Debug);
        second.TopicPrefix.Should().Be("home/lego");
    }

    [Fact]
    public void EmptyPrefix_RestoresTheDefault()
    {
        var settings = Create();
        settings.TopicPrefix = "custom";

        settings.TopicPrefix = string.Empty;

        settings.TopicPrefix.Should().Be("bc2/desktop-4f2a");
    }

    [Fact]
    public void ClientId_IsGeneratedOnceAndStaysStable()
    {
        var preferences = new MemoryPreferences();

        var first = Create(preferences).ClientId;
        var second = Create(preferences).ClientId;

        first.Should().MatchRegex("^bc2-[0-9a-f]{8}$");
        second.Should().Be(first);
    }

    [Fact]
    public void BrokenStoredEnum_FallsBackToTheDefault()
    {
        var preferences = new MemoryPreferences();
        preferences.Set("LogLevel", "Verbose42", "Mqtt");
        preferences.Set("Tls", "99", "Mqtt");

        var settings = Create(preferences);

        settings.LogLevel.Should().Be(MqttLogLevelSetting.Warning);
        settings.Tls.Should().Be(MqttTlsMode.Off);
    }

    [Fact]
    public void SecretStore_FallsBackToPreferences_WhenSecureStorageIsNotAvailable()
    {
        // SecureStorage throws outside of a MAUI app, exactly like on unpackaged Windows.
        var preferences = new MemoryPreferences();
        var store = new MqttSecretStore(preferences);

        store.Write("hunter2");

        store.Read().Should().Be("hunter2");
        new MqttSecretStore(preferences).Read().Should().Be("hunter2");
    }

    [Fact]
    public void SecretStore_ReadsNullWhenNothingIsStored()
        => new MqttSecretStore(new MemoryPreferences()).Read().Should().BeNull();
}
