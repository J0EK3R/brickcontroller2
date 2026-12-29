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
    /// <summary>
    /// Name of the environment variable that keeps the request lines (value <c>on</c>).
    /// </summary>
    public const string RequestLogVariable = "BC2_MCP_REQUEST_LOG";

    private static readonly object Gate = new();
    private static bool _installed;

    private readonly Action<LogMessageReceivedEventArgs> _sink;

    /// <summary>
    /// Creates the filter with the Swan console logger as the target of the messages that pass.
    /// </summary>
    public SwanConsoleFilter()
        : this(ConsoleLogger.Instance.Log)
    {
    }

    /// <summary>
    /// Creates the filter with an own target (tests).
    /// </summary>
    /// <param name="sink">Receives the messages of level Warning and above.</param>
    public SwanConsoleFilter(Action<LogMessageReceivedEventArgs> sink)
    {
        _sink = sink;
    }

    /// <inheritdoc />
    public LogLevel LogLevel => LogLevel.Warning;

    /// <summary>
    /// Installs the filter unless <c>BC2_MCP_REQUEST_LOG=on</c> asks for the request lines (Swan writes them at level Info).
    /// </summary>
    /// <param name="variableValue">Value of <see cref="RequestLogVariable"/>, null when unset.</param>
    /// <returns>True when the filter is active afterwards, false when the request lines stay.</returns>
    public static bool InstallUnlessRequestLogOn(string? variableValue)
    {
        if (string.Equals(variableValue, "on", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Install();
        return true;
    }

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
            _sink(logEvent);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // nothing to release: the console logger belongs to Swan
    }
}
