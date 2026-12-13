// Filters log messages (level, loop guard, rate limit) and queues them as P/log/<level> messages.
using System;
using BrickController2.Helpers;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Settings;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// The common back end of <see cref="MqttLogSink"/> and <see cref="MqttLoggerProvider"/>. As an <see cref="IMqttFeature"/> it
/// reads the minimum level when a session starts and registers the sink with <see cref="Log.AddSink"/> for the session.
/// Loop guard: categories of this block and MQTTnet and everything produced on the sender task are never published.
/// </summary>
public sealed class MqttLogPipeline : IMqttFeature
{
    // Categories that must not be forwarded, otherwise publishing a line could produce the next line.
    private static readonly string[] ExcludedCategoryPrefixes = ["BrickController2.Mqtt", "MQTTnet"];

    private readonly IMqttOutbox _outbox;
    private readonly MqttTopics _topics;
    private readonly IMqttSettings _settings;
    private readonly TimeProvider _time;
    private readonly LogRateLimiter _limiter;
    private volatile int _minLevel = (int)LogLevel.None; // nothing is forwarded until a session starts
    private IDisposable? _registration;

    /// <summary>
    /// Creates the pipeline.
    /// </summary>
    /// <param name="outbox">Where messages are queued.</param>
    /// <param name="topics">Topic builder.</param>
    /// <param name="settings">Source of the minimum level.</param>
    /// <param name="time">Clock.</param>
    public MqttLogPipeline(IMqttOutbox outbox, MqttTopics topics, IMqttSettings settings, TimeProvider time)
    {
        _outbox = outbox;
        _topics = topics;
        _settings = settings;
        _time = time;
        _limiter = new LogRateLimiter(time);
    }

    /// <inheritdoc />
    public void Start()
    {
        _minLevel = (int)ToMinimumLevel(_settings.LogLevel);
        _registration ??= Log.AddSink(new MqttLogSink(this));
    }

    /// <inheritdoc />
    public void Stop()
    {
        _minLevel = (int)LogLevel.None;
        _registration?.Dispose();
        _registration = null;
    }

    /// <inheritdoc />
    public void PublishSnapshot()
    {
        // log lines are events, there is no state to republish
    }

    /// <summary>
    /// Whether a message of this level and category would be published right now (cheap; called before formatting).
    /// </summary>
    /// <param name="level">Level of the message.</param>
    /// <param name="category">Logger category or <see cref="MqttLogSink.Source"/>.</param>
    public bool IsEnabled(LogLevel level, string category)
        => level != LogLevel.None
        && (int)level >= _minLevel
        && _outbox.IsConnected
        && !MqttSendContext.IsSending
        && !IsExcluded(category);

    /// <summary>
    /// Queues a message when it passes all filters. Never throws and never blocks.
    /// </summary>
    /// <param name="level">Level of the message.</param>
    /// <param name="source">Logger category or <see cref="MqttLogSink.Source"/>.</param>
    /// <param name="message">The message text.</param>
    /// <param name="exception">Optional exception.</param>
    public void Submit(LogLevel level, string source, string message, Exception? exception)
    {
        if (!IsEnabled(level, source))
        {
            return;
        }

        try
        {
            if (!_limiter.TryAcquire(out var dropped))
            {
                return;
            }

            if (dropped > 0)
            {
                Enqueue(LogLevel.Warning, "mqtt", $"{dropped} log messages dropped (rate limit)", null);
            }

            Enqueue(level, source, message, exception);
        }
        catch (Exception)
        {
            // logging must never break the code that logs
        }
    }

    private void Enqueue(LogLevel level, string source, string message, Exception? exception)
    {
        var name = MqttPayloads.LevelName(level);
        var payload = MqttPayloads.LogLine(_time.GetUtcNow(), name, source, message, exception);
        _outbox.Enqueue(new MqttOutgoing(_topics.Log(name), payload, MqttPayloads.LogQos(level), false));
    }

    private static bool IsExcluded(string category)
    {
        foreach (var prefix in ExcludedCategoryPrefixes)
        {
            if (category.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Maps the row value to the lowest Microsoft.Extensions.Logging level that is forwarded.
    private static LogLevel ToMinimumLevel(MqttLogLevelSetting setting) => setting switch
    {
        MqttLogLevelSetting.Error => LogLevel.Error,
        MqttLogLevelSetting.Warning => LogLevel.Warning,
        MqttLogLevelSetting.Info => LogLevel.Information,
        MqttLogLevelSetting.Debug => LogLevel.Trace,
        _ => LogLevel.None,
    };
}
