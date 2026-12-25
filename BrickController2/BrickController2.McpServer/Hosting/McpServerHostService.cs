// Lifecycle of the MCP server: starts/stops the HTTP host and the capture, and publishes the status.
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using System.Collections.Generic;
using BrickController2.Helpers;
using BrickController2.McpServer.Access;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Security;
using BrickController2.McpServer.Settings;
using Microsoft.Extensions.Logging;

namespace BrickController2.McpServer.Hosting;

/// <summary>
/// State of the server.
/// </summary>
public enum McpServerState
{
    /// <summary>
    /// Switched off.
    /// </summary>
    Stopped,

    /// <summary>
    /// Start in progress.
    /// </summary>
    Starting,

    /// <summary>
    /// Listening.
    /// </summary>
    Running,

    /// <summary>
    /// Start failed; see <see cref="McpServerStatus.Error"/>.
    /// </summary>
    Error,
}

/// <summary>
/// Snapshot of the server state for the settings rows.
/// </summary>
/// <param name="State">Current state.</param>
/// <param name="Url">Endpoint URL while running, otherwise null.</param>
/// <param name="Error">Error text in state <see cref="McpServerState.Error"/>, otherwise null.</param>
public sealed record McpServerStatus(McpServerState State, string? Url, string? Error);

/// <summary>
/// What the settings rows need from the server service (also the seam for unit tests).
/// </summary>
public interface IMcpServerService
{
    /// <summary>
    /// Current status.
    /// </summary>
    McpServerStatus Status { get; }

    /// <summary>
    /// Raised (on any thread) when <see cref="Status"/> changed.
    /// </summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// Whether the server is switched on.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Configured TCP port.
    /// </summary>
    int Port { get; }

    /// <summary>
    /// Configured trace buffer capacity.
    /// </summary>
    int TraceCapacity { get; }

    /// <summary>
    /// The current token.
    /// </summary>
    string Token { get; }

    /// <summary>
    /// Switches the server on or off (persisted).
    /// </summary>
    Task SetEnabledAsync(bool enabled);

    /// <summary>
    /// Changes the port (persisted) and restarts a running server.
    /// </summary>
    Task SetPortAsync(int port);

    /// <summary>
    /// Changes the trace capacity (persisted); the buffers are emptied.
    /// </summary>
    void SetTraceCapacity(int capacity);

    /// <summary>
    /// Creates a new token; clients with the old token are rejected from now on.
    /// </summary>
    string RegenerateToken();

    /// <summary>
    /// The <c>claude mcp add</c> command that connects to this server.
    /// </summary>
    string BuildClaudeCommand();

    /// <summary>
    /// The complete access for another device (LAN address chosen now, token) for the QR code; no access while the server is not running.
    /// </summary>
    McpAccess GetAccess();

    /// <summary>
    /// Re-reads the LAN address of a running server and updates the status URL when it changed (the address may change after the start,
    /// e.g. Wi-Fi connected later).
    /// </summary>
    void RefreshAddress();
}

/// <summary>
/// Singleton that owns the HTTP host. Created at container build (<see cref="IStartable"/>); starts the server
/// when it was enabled before. All start/stop operations are serialized and failures only change the status.
/// </summary>
public sealed class McpServerHostService : IMcpServerService, IStartable, IDisposable
{
    private readonly IMcpSettings _settings;
    private readonly IMcpTokenStore _tokens;
    private readonly IMcpHttpHost _host;
    // Lazy: the endpoint pulls in all tools (and with them the device manager); do not create those at container build time.
    private readonly Lazy<McpHttpEndpoint> _endpoint;
    private readonly McpRuntimeState _state;
    private readonly TraceBuffer _trace;
    private readonly BleTrafficBuffer _ble;
    private readonly Lazy<DeviceEventsObserver> _deviceEvents;
    private readonly UnhandledExceptionObserver _exceptions;
    private readonly McpLogSink _logSink;
    private readonly DebugTraceListener _debugListener;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private McpServerStatus _status = new(McpServerState.Stopped, null, null);
    private IDisposable? _logRegistration;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public McpServerHostService(
        IMcpSettings settings,
        IMcpTokenStore tokens,
        IMcpHttpHost host,
        Lazy<McpHttpEndpoint> endpoint,
        McpRuntimeState state,
        TraceBuffer trace,
        BleTrafficBuffer ble,
        Lazy<DeviceEventsObserver> deviceEvents,
        UnhandledExceptionObserver exceptions,
        McpLogSink logSink,
        DebugTraceListener debugListener)
    {
        _settings = settings;
        _tokens = tokens;
        _host = host;
        _endpoint = endpoint;
        _state = state;
        _trace = trace;
        _ble = ble;
        _deviceEvents = deviceEvents;
        _exceptions = exceptions;
        _logSink = logSink;
        _debugListener = debugListener;
    }

    /// <summary>
    /// Reads the addresses of this device: the network interfaces; tests replace it. Deliberately not a constructor parameter:
    /// Autofac would fill an optional <c>Func&lt;T&gt;</c> parameter with a factory of its own (an empty list) instead of the default.
    /// </summary>
    internal Func<AddressScan> AddressScanner { get; set; } = NetworkAddressProvider.Scan;

    /// <inheritdoc />
    public event EventHandler? StatusChanged;

    /// <inheritdoc />
    public McpServerStatus Status => Volatile.Read(ref _status);

    /// <inheritdoc />
    public bool IsEnabled => _settings.Enabled;

    /// <inheritdoc />
    public int Port => _settings.Port;

    /// <inheritdoc />
    public int TraceCapacity => _settings.TraceCapacity;

    /// <inheritdoc />
    public string Token => _tokens.GetToken();

    /// <summary>
    /// Called by Autofac when the container is built: applies the stored capacity and starts the server if it is enabled.
    /// </summary>
    public void Start()
    {
        ApplyCapacity(_settings.TraceCapacity);
        if (_settings.Enabled)
        {
            // Do not block the container build / app start: the HTTP host starts in the background.
            _ = Task.Run(RestartAsync);
        }
    }

    /// <inheritdoc />
    public Task SetEnabledAsync(bool enabled)
    {
        _settings.Enabled = enabled;
        return RestartAsync();
    }

    /// <inheritdoc />
    public Task SetPortAsync(int port)
    {
        _settings.Port = port;
        return RestartAsync();
    }

    /// <inheritdoc />
    public void SetTraceCapacity(int capacity)
    {
        _settings.TraceCapacity = capacity;
        ApplyCapacity(capacity);
    }

    /// <inheritdoc />
    public string RegenerateToken()
    {
        var token = _tokens.Regenerate();
        // Not a status change, but everybody who shows the old token (open QR code, token prefix) must refresh.
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return token;
    }

    /// <inheritdoc />
    public void RefreshAddress()
    {
        // A start/stop in progress owns the status: skip instead of racing with it.
        if (!_gate.Wait(0))
        {
            return;
        }

        try
        {
            var current = Status;
            if (current.State != McpServerState.Running)
            {
                return;
            }

            var url = EndpointUrl(FirstAddress());
            if (url != current.Url)
            {
                SetStatus(current with { Url = url });
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public McpAccess GetAccess()
    {
        if (!_settings.Enabled || Status.State != McpServerState.Running)
        {
            return McpAccess.Unavailable(McpAccessState.ServerOff);
        }

        var urls = RankedAddresses(log: true).Select(c => EndpointUrl(c.Address)).ToList();
        if (urls.Count == 0)
        {
            return McpAccess.Unavailable(McpAccessState.NoAddress);
        }

        return McpAccess.Available(urls[0], urls.Skip(1).ToList(), McpAccessBuilder.BuildPayload(urls[0], _tokens.GetToken()));
    }

    /// <inheritdoc />
    public string BuildClaudeCommand()
    {
        var url = Status.Url ?? EndpointUrl(FirstAddress());
        return $"claude mcp add --transport http bc2 {url} --header \"Authorization: Bearer {_tokens.GetToken()}\"";
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            StopCapture();
            _host.StopAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops the server and starts it again when it is enabled (used for enable, disable and port change).
    /// </summary>
    private async Task RestartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await _host.StopAsync();
            StopCapture();

            if (!_settings.Enabled)
            {
                SetStatus(new McpServerStatus(McpServerState.Stopped, null, null));
                return;
            }

            await StartAsyncCore();
        }
        catch (Exception ex)
        {
            // Nothing in here may crash the app: the problem is shown in the status line.
            StopCapture();
            SetStatus(new McpServerStatus(McpServerState.Error, null, ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartAsyncCore()
    {
        SetStatus(new McpServerStatus(McpServerState.Starting, null, null));
        _ = _tokens.GetToken(); // make sure a token exists before the first request arrives
        StartCapture();
        await _host.StartAsync(_settings.Port, _endpoint.Value.HandleAsync);

        var url = EndpointUrl(FirstAddress(log: true));
        _trace.Add(LogLevel.Information, "mcp", $"server listening on port {_settings.Port}");
        SetStatus(new McpServerStatus(McpServerState.Running, url, null));
    }

    private void StartCapture()
    {
        _state.Reset();
        _state.CaptureEnabled = true;
        _deviceEvents.Value.Start();
        _exceptions.Start();
        // In DEBUG builds the Trace listener below already sees every Log message; a sink would record it twice.
        if (!LogMirrorProbe.IsLogMirroredToDebugOutput)
        {
            _logRegistration ??= Log.AddSink(_logSink);
        }

        if (!Trace.Listeners.Contains(_debugListener))
        {
            Trace.Listeners.Add(_debugListener);
        }
    }

    private void StopCapture()
    {
        _state.CaptureEnabled = false;
        // Not yet created means never started, so there is nothing to stop.
        if (_deviceEvents.IsValueCreated)
        {
            _deviceEvents.Value.Stop();
        }

        _exceptions.Stop();
        _logRegistration?.Dispose();
        _logRegistration = null;
        Trace.Listeners.Remove(_debugListener);
    }

    private void ApplyCapacity(int capacity)
    {
        // BLE telegrams are more numerous than log lines: the BLE buffer is twice as large.
        _trace.Entries.Resize(capacity);
        _trace.Entries.Clear();
        _ble.Entries.Resize(capacity * 2);
        _ble.Clear();
    }

    private string FirstAddress(bool log = false) => RankedAddresses(log).FirstOrDefault()?.Address ?? "localhost";

    /// <summary>
    /// The usable addresses, best first. With <paramref name="log"/> one trace line tells how every interface was read (only when
    /// an address is really needed: server start, QR access), so a missing address can be diagnosed over MCP.
    /// </summary>
    private IReadOnlyList<LanCandidate> RankedAddresses(bool log)
    {
        var scan = AddressScanner();
        if (log)
        {
            _trace.Add(LogLevel.Information, "mcp", scan.Diagnostics);
        }

        return NetworkAddressProvider.PickBest(scan.Candidates);
    }

    private string EndpointUrl(string address) => $"http://{address}:{_settings.Port}{McpHttpEndpoint.Path}";

    private void SetStatus(McpServerStatus status)
    {
        Volatile.Write(ref _status, status);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
