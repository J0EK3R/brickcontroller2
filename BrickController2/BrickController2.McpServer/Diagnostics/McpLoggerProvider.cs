// ILoggerProvider that copies every Microsoft.Extensions.Logging message into the trace buffer.
using System;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// Logger provider registered in the container; the app's <see cref="ILoggerFactory"/> picks it up,
/// so all <c>ILogger&lt;T&gt;</c> output of the app is also written to the <see cref="TraceBuffer"/>.
/// </summary>
public sealed class McpLoggerProvider : ILoggerProvider
{
    private readonly TraceBuffer _trace;

    /// <summary>
    /// Creates the provider.
    /// </summary>
    /// <param name="trace">Target buffer.</param>
    public McpLoggerProvider(TraceBuffer trace)
    {
        _trace = trace;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new TraceLogger(_trace, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
        // nothing to release
    }

    /// <summary>
    /// Logger of one category.
    /// </summary>
    private sealed class TraceLogger(TraceBuffer trace, string category) : ILogger
    {
        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && trace.IsCapturing;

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

            trace.Add(logLevel, category, exception is null ? message : $"{message} | {exception}");
        }
    }
}
