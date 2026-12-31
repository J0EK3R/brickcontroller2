// RecordingLogger: a logger that keeps every entry, so tests can assert the level and the text of what the host logged.
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// Records the log entries of one component. Usable as <see cref="ILogger{T}"/> of any category, and as the logger factory of
/// the stick service (every category writes into the same list).
/// </summary>
/// <typeparam name="T">The category the code under test expects.</typeparam>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly object _lock = new();
    private readonly List<(LogLevel Level, string Message)> _entries = new();

    /// <summary>
    /// Snapshot of the entries so far.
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
}
