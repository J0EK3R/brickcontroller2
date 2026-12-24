// LogBuffer: in-memory ring buffer of recent log lines plus the logger provider that fills it.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace BrickController2.Web.Services;

/// <summary>
/// Keeps the last N formatted log lines for the status page.
/// </summary>
public sealed class LogBuffer
{
    private readonly object _lock = new();
    private readonly Queue<string> _lines = new();
    private readonly int _capacity;

    /// <summary>
    /// Creates the buffer.
    /// </summary>
    /// <param name="capacity">Maximum number of lines kept.</param>
    public LogBuffer(int capacity = 300) => _capacity = capacity;

    /// <summary>
    /// Appends a line, dropping the oldest when full.
    /// </summary>
    public void Add(string line)
    {
        lock (_lock)
        {
            _lines.Enqueue(line);
            while (_lines.Count > _capacity)
            {
                _lines.Dequeue();
            }
        }
    }

    /// <summary>
    /// The newest lines, oldest first.
    /// </summary>
    /// <param name="count">Maximum number of lines.</param>
    public IReadOnlyList<string> Last(int count = 100)
    {
        lock (_lock)
        {
            return _lines.Skip(Math.Max(0, _lines.Count - count)).ToArray();
        }
    }
}

/// <summary>
/// Logger provider writing every message at information level or above into a <see cref="LogBuffer"/>.
/// </summary>
public sealed class LogBufferProvider : ILoggerProvider
{
    private readonly LogBuffer _buffer;

    /// <summary>
    /// Creates the provider.
    /// </summary>
    public LogBufferProvider(LogBuffer buffer) => _buffer = buffer;

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new BufferLogger(_buffer, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <summary>
    /// Logger that formats a line and hands it to the buffer.
    /// </summary>
    private sealed class BufferLogger(LogBuffer buffer, string category) : ILogger
    {
        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var shortCategory = category[(category.LastIndexOf('.') + 1)..];
            var text = $"{DateTime.Now:HH:mm:ss} {logLevel.ToString()[..4].ToUpperInvariant()} {shortCategory}: {formatter(state, exception)}";
            buffer.Add(exception is null ? text : text + " | " + exception.GetType().Name + ": " + exception.Message);
        }
    }
}
