using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BrickController2.Helpers;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Publishing;
using BrickController2.Mqtt.Settings;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BrickController2.Tests.Mqtt;

/// <summary>
/// Log forwarding: level filter, loop guard, rate limit, ILogger provider and the Log sink.
/// </summary>
public class MqttLogTests
{
    // A rig whose queue is active and "connected" but without a running service, so the tests read the queue directly.
    private static (ClientRig Rig, Func<MqttOutgoing[]> Take) Create(MqttLogLevelSetting level)
    {
        var rig = new ClientRig();
        rig.Topics.SetPrefix("bc2/test");
        rig.Settings.LogLevel = level;
        rig.Queue.SetActive(true);
        rig.Queue.SetConnected(true);
        rig.Log.Start();
        MqttOutgoing[] Take()
        {
            var items = new List<MqttOutgoing>();
            while (rig.Queue.Reader.TryRead(out var message))
            {
                items.Add(message);
            }

            return [.. items];
        }

        return (rig, Take);
    }

    [Theory]
    [InlineData(MqttLogLevelSetting.Error, LogLevel.Warning, false)]
    [InlineData(MqttLogLevelSetting.Error, LogLevel.Error, true)]
    [InlineData(MqttLogLevelSetting.Warning, LogLevel.Information, false)]
    [InlineData(MqttLogLevelSetting.Warning, LogLevel.Warning, true)]
    [InlineData(MqttLogLevelSetting.Info, LogLevel.Debug, false)]
    [InlineData(MqttLogLevelSetting.Info, LogLevel.Information, true)]
    [InlineData(MqttLogLevelSetting.Debug, LogLevel.Trace, true)]
    [InlineData(MqttLogLevelSetting.Debug, LogLevel.Critical, true)]
    [InlineData(MqttLogLevelSetting.Off, LogLevel.Critical, false)]
    public void MinimumLevel_Filters(MqttLogLevelSetting setting, LogLevel level, bool published)
    {
        var (rig, take) = Create(setting);

        rig.Log.Submit(level, "log", "message", null);

        take().Length.Should().Be(published ? 1 : 0);
    }

    [Theory]
    [InlineData(LogLevel.Trace, "debug", 0)]
    [InlineData(LogLevel.Information, "info", 0)]
    [InlineData(LogLevel.Warning, "warn", 1)]
    [InlineData(LogLevel.Critical, "error", 1)]
    public void Messages_GoToTheLevelTopic_WithTheContractQosAndNoRetain(LogLevel level, string topic, int qos)
    {
        var (rig, take) = Create(MqttLogLevelSetting.Debug);

        rig.Log.Submit(level, "Some.Category", "hello", new InvalidOperationException("bad"));

        var message = take().Should().ContainSingle().Subject;
        (message.Topic, message.QosLevel, message.Retain).Should().Be(($"bc2/test/log/{topic}", qos, false));
        var json = JsonDocument.Parse(message.Payload).RootElement;
        json.GetProperty("source").GetString().Should().Be("Some.Category");
        json.GetProperty("exception").GetString().Should().Be("InvalidOperationException: bad");
    }

    [Fact]
    public void NotConnected_NothingIsPublished_AndIsEnabledIsFalse()
    {
        var (rig, take) = Create(MqttLogLevelSetting.Debug);
        rig.Queue.SetConnected(false);

        rig.Log.IsEnabled(LogLevel.Error, "x").Should().BeFalse();
        rig.Log.Submit(LogLevel.Error, "x", "m", null);

        take().Should().BeEmpty();
    }

    [Theory]
    [InlineData("BrickController2.Mqtt.Connection.MqttClientService")]
    [InlineData("MQTTnet.Client.MqttClient")]
    public void LoopGuard_IgnoresCategoriesOfTheBlockAndTheLibrary(string category)
    {
        var (rig, take) = Create(MqttLogLevelSetting.Debug);

        rig.Log.Submit(LogLevel.Error, category, "m", null);

        take().Should().BeEmpty();
    }

    [Fact]
    public async Task LoopGuard_IgnoresEverythingProducedOnTheSenderTask()
    {
        var (rig, take) = Create(MqttLogLevelSetting.Debug);

        await Task.Run(() =>
        {
            MqttSendContext.MarkSender();
            rig.Log.Submit(LogLevel.Error, "log", "produced while sending", null);
        });
        rig.Log.Submit(LogLevel.Error, "log", "normal", null);

        take().Should().ContainSingle().Which.Payload.Should().Contain("normal");
    }

    [Fact]
    public void RateLimit_DropsTheExcess_AndAnnouncesItOnceInTheNextSecond()
    {
        var (rig, take) = Create(MqttLogLevelSetting.Debug);

        for (var i = 0; i < 25; i++)
        {
            rig.Log.Submit(LogLevel.Information, "log", $"line {i}", null);
        }

        take().Should().HaveCount(20);

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Log.Submit(LogLevel.Information, "log", "next", null);

        var messages = take();
        messages.Should().HaveCount(2);
        messages[0].Topic.Should().Be("bc2/test/log/warn");
        messages[0].Payload.Should().Contain("5 log messages dropped");
    }

    [Fact]
    public void Provider_IsDisabledWhenOffOrDisconnected_SoNothingIsFormatted()
    {
        var (rig, take) = Create(MqttLogLevelSetting.Off);
        var logger = new MqttLoggerProvider(rig.Log).CreateLogger("Some.Category");
        var formatted = 0;

        logger.IsEnabled(LogLevel.Error).Should().BeFalse();
        logger.Log(LogLevel.Error, new EventId(1), "state", null, (_, _) => { formatted++; return "x"; });

        formatted.Should().Be(0);
        take().Should().BeEmpty();
    }

    [Fact]
    public void Provider_ForwardsEnabledMessages_AndSurvivesAFailingFormatter()
    {
        var (rig, take) = Create(MqttLogLevelSetting.Warning);
        var logger = new MqttLoggerProvider(rig.Log).CreateLogger("Some.Category");

        logger.LogWarning("device {Name} lost", "Crane");
        logger.Log(LogLevel.Error, new EventId(1), "state", null, (Func<string, Exception?, string>)((_, _) => throw new InvalidOperationException("format")));

        var messages = take();
        messages.Should().HaveCount(2);
        messages[0].Payload.Should().Contain("device Crane lost");
        messages[1].Payload.Should().Contain("log formatting failed");
    }

    [Fact]
    public void Provider_NeverForwardsItsOwnCategories()
    {
        var (rig, take) = Create(MqttLogLevelSetting.Debug);
        var logger = new MqttLoggerProvider(rig.Log).CreateLogger("BrickController2.Mqtt.Anything");

        logger.IsEnabled(LogLevel.Error).Should().BeFalse();
        logger.LogError("x");

        take().Should().BeEmpty();
    }

    [Fact]
    public void LogSink_ReceivesTheStaticLog_WhileTheSessionRuns_AndNotAfterStop()
    {
        var (rig, take) = Create(MqttLogLevelSetting.Debug);
        var marker = Guid.NewGuid().ToString("N");

        Log.Error($"before {marker}", new InvalidOperationException("x"));
        rig.Log.Stop();
        Log.Error($"after {marker}");

        // The static Log is shared with other tests running in parallel: only look for our marker.
        var mine = take().Where(m => m.Payload.Contains(marker)).ToArray();
        mine.Should().ContainSingle().Which.Payload.Should().Contain("before");
    }
}
