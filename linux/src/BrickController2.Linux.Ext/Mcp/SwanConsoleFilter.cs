// SwanConsoleFilter: the console output of EmbedIO (Swan) reduced to warnings and errors.
using System;
using Swan.Logging;

namespace BrickController2.Linux.Ext.Mcp;

/// <summary>
/// Replaces the default Swan console logger by one that only forwards warnings, errors and fatal messages, so the per request
/// information lines of EmbedIO no longer fill the journal while problems stay visible.
/// </summary>
public sealed class SwanConsoleFilter : ILogger
{
    private static readonly object Gate = new();
    private static bool _installed;

    /// <inheritdoc />
    public LogLevel LogLevel => LogLevel.Warning;

    /// <summary>
    /// Swaps the loggers once per process (several hosts in one test process call it again; that is a no-op).
    /// </summary>
    public static void Install()
    {
        lock (Gate)
        {
            if (_installed)
            {
                return;
            }

            _installed = true;
            try
            {
                Logger.UnregisterLogger<ConsoleLogger>();
            }
            catch (InvalidOperationException)
            {
                // not registered (already removed by someone else): only ours is added
            }

            Logger.RegisterLogger(new SwanConsoleFilter());
        }
    }

    /// <inheritdoc />
    public void Log(LogMessageReceivedEventArgs logEvent)
    {
        if (logEvent.MessageType >= LogLevel.Warning)
        {
            ConsoleLogger.Instance.Log(logEvent);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // nothing to release: the console logger belongs to Swan
    }
}
