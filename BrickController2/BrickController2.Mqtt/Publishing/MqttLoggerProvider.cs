// ILoggerProvider that forwards Microsoft.Extensions.Logging messages to the log pipeline.
using System;
using Microsoft.Extensions.Logging;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Registered in the container; the app's <see cref="ILoggerFactory"/> picks it up, so <c>ILogger&lt;T&gt;</c> output
/// (for example of the device manager) is forwarded as well. <c>IsEnabled</c> is false whenever nothing would be
/// published, so disabled logging costs no message formatting.
/// </summary>
public sealed class MqttLoggerProvider : ILoggerProvider
{
    private readonly MqttLogPipeline _pipeline;

    /// <summary>
    /// Creates the provider.
    /// </summary>
    /// <param name="pipeline">The pipeline that filters and publishes.</param>
    public MqttLoggerProvider(MqttLogPipeline pipeline)
    {
        _pipeline = pipeline;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new PipelineLogger(_pipeline, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
        // nothing to release
    }

    // Logger of one category.
    private sealed class PipelineLogger(MqttLogPipeline pipeline, string category) : ILogger
    {
        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => pipeline.IsEnabled(logLevel, category);

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            // The formatter is user code; a failing formatter must not break the logging call site.
            string message;
            try
            {
                message = formatter(state, exception);
            }
            catch (Exception ex)
            {
                message = $"<log formatting failed: {ex.Message}>";
            }

            pipeline.Submit(logLevel, category, message, exception);
        }
    }
}
