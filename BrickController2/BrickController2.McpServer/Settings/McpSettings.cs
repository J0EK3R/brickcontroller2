// Persistent settings of the MCP server (stored in the app preferences, section "Mcp").
using BrickController2.UI.Services.Preferences;

namespace BrickController2.McpServer.Settings;

/// <summary>
/// Values the user can change on the settings page. The token is stored separately by <see cref="Security.IMcpTokenStore"/>.
/// </summary>
public interface IMcpSettings
{
    /// <summary>
    /// Whether the server is switched on (default false).
    /// </summary>
    bool Enabled { get; set; }

    /// <summary>
    /// TCP port (default 8765).
    /// </summary>
    int Port { get; set; }

    /// <summary>
    /// Capacity of the trace buffer in entries (default 2000).
    /// </summary>
    int TraceCapacity { get; set; }
}

/// <inheritdoc />
public sealed class McpSettings : IMcpSettings
{
    /// <summary>
    /// Default TCP port.
    /// </summary>
    public const int DefaultPort = 8765;

    /// <summary>
    /// Smallest allowed port (above the well-known ports).
    /// </summary>
    public const int MinPort = 1024;

    /// <summary>
    /// Largest allowed port.
    /// </summary>
    public const int MaxPort = 65535;

    /// <summary>
    /// Default trace capacity.
    /// </summary>
    public const int DefaultTraceCapacity = 2000;

    private const string Section = "Mcp";
    private readonly IPreferencesService _preferences;

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="preferences">Backing storage.</param>
    public McpSettings(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <inheritdoc />
    public bool Enabled
    {
        get => _preferences.Get("Enabled", false, Section);
        set => _preferences.Set("Enabled", value, Section);
    }

    /// <inheritdoc />
    public int Port
    {
        get => _preferences.Get("Port", DefaultPort, Section);
        set => _preferences.Set("Port", value, Section);
    }

    /// <inheritdoc />
    public int TraceCapacity
    {
        get => _preferences.Get("TraceCapacity", DefaultTraceCapacity, Section);
        set => _preferences.Set("TraceCapacity", value, Section);
    }

    /// <summary>
    /// Whether a port number is acceptable.
    /// </summary>
    /// <param name="port">The port to check.</param>
    public static bool IsValidPort(int port) => port is >= MinPort and <= MaxPort;
}
