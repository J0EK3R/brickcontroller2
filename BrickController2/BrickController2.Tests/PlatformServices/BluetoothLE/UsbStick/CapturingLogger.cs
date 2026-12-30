// Test logger that records every log entry, so tests can assert the level and the number of warnings.
using System;
using System.Collections.Generic;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using Microsoft.Extensions.Logging;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

/// <summary>
/// Collects log entries (level + formatted message) in memory. Also usable as <see cref="ILoggerFactory"/> provider
/// through <see cref="Factory"/> so one instance sees the output of every category. It implements the generic
/// interface of the stick connection so it can be handed to the connection directly.
/// </summary>
internal sealed class CapturingLogger : ILogger<UsbStickConnection>
{
    private readonly object _lock = new();
    private readonly List<(LogLevel Level, string Message)> _entries = new();

    /// <summary>
    /// Snapshot of the entries logged so far.
    /// </summary>
    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>
    /// A logger factory whose loggers all write into this instance.
    /// </summary>
    public ILoggerFactory Factory => new CapturingFactory(this);

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lock)
        {
            _entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class CapturingFactory(CapturingLogger logger) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }
}
