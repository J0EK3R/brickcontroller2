// Receives the messages of BrickController2.Helpers.Log (any build) and hands them to the log pipeline.
using System;
using BrickController2.Helpers;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// <see cref="ILogSink"/> registered with <see cref="Log.AddSink"/> while an MQTT session runs.
/// </summary>
public sealed class MqttLogSink : ILogSink
{
    /// <summary>
    /// Source name used for messages from <see cref="Log"/>.
    /// </summary>
    public const string Source = "log";

    private readonly MqttLogPipeline _pipeline;

    /// <summary>
    /// Creates the sink.
    /// </summary>
    /// <param name="pipeline">The pipeline that filters and publishes.</param>
    public MqttLogSink(MqttLogPipeline pipeline)
    {
        _pipeline = pipeline;
    }

    /// <inheritdoc />
    public void Write(LogLevel level, string message, Exception? exception)
        => _pipeline.Submit(level, Source, message, exception);
}
