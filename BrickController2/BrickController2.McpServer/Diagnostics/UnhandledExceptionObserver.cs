// Writes unhandled and unobserved exceptions into the trace buffer.
using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Diagnostics;

/// <summary>
/// Subscribes to <see cref="AppDomain.UnhandledException"/> and <see cref="TaskScheduler.UnobservedTaskException"/>.
/// It only observes: the exceptions are not marked as handled.
/// </summary>
public sealed class UnhandledExceptionObserver : IDisposable
{
    private readonly TraceBuffer _trace;
    private bool _running;

    /// <summary>
    /// Creates the observer.
    /// </summary>
    /// <param name="trace">Target buffer.</param>
    public UnhandledExceptionObserver(TraceBuffer trace)
    {
        _trace = trace;
    }

    /// <summary>
    /// Starts observing.
    /// </summary>
    public void Start()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobserved;
    }

    /// <summary>
    /// Stops observing.
    /// </summary>
    public void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
        TaskScheduler.UnobservedTaskException -= OnUnobserved;
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    internal void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
        => _trace.Add(LogLevel.Critical, "exception", $"unhandled (terminating={e.IsTerminating}): {e.ExceptionObject}");

    private void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        => _trace.Add(LogLevel.Error, "exception", $"unobserved task exception: {e.Exception}");
}
