// Keeps the core output store of DeviceOutputObservers alive while the MCP server is enabled.
using System;
using Autofac;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Hosting;

namespace BrickController2.McpServer.Outputs;

/// <summary>
/// The core only stores the last channel values of the playback while at least one
/// <see cref="IDeviceOutputObserver"/> is registered. This observer is that registration: it is added while the
/// MCP server is enabled and removed again when it is switched off, so the playback pays nothing while MCP is off.
/// The values themselves are read from <see cref="DeviceOutputObservers.GetLastValues"/>, therefore
/// <see cref="OnOutputChanged"/> does nothing.
/// </summary>
public sealed class PlaybackOutputObserver : IDeviceOutputObserver, IStartable, IDisposable
{
    private readonly IMcpServerService _server;
    private readonly object _lock = new();
    private IDisposable? _registration;
    private bool _disposed;

    /// <summary>
    /// Creates the observer.
    /// </summary>
    /// <param name="server">Tells whether the MCP server is enabled.</param>
    public PlaybackOutputObserver(IMcpServerService server)
    {
        _server = server;
    }

    /// <summary>
    /// Whether the observer is currently registered in the core.
    /// </summary>
    public bool IsRegistered
    {
        get
        {
            lock (_lock)
            {
                return _registration is not null;
            }
        }
    }

    /// <inheritdoc />
    public void OnOutputChanged(Device device, int channel, float value)
    {
        // Nothing to do: the core keeps the values, this class only keeps the store switched on.
        // The core may call us once more after the registration was disposed (harmless here).
    }

    /// <summary>
    /// Follows the enabled state of the server (called by Autofac when the container is built).
    /// </summary>
    public void Start()
    {
        _server.StatusChanged += OnStatusChanged;
        Synchronize();
    }

    /// <summary>
    /// Unsubscribes and removes the registration.
    /// </summary>
    public void Dispose()
    {
        _server.StatusChanged -= OnStatusChanged;
        lock (_lock)
        {
            _disposed = true;
            _registration?.Dispose();
            _registration = null;
        }
    }

    private void OnStatusChanged(object? sender, EventArgs e) => Synchronize();

    /// <summary>
    /// Registers or unregisters so that the registration state matches <see cref="IMcpServerService.IsEnabled"/>.
    /// </summary>
    private void Synchronize()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_server.IsEnabled && _registration is null)
            {
                _registration = DeviceOutputObservers.Add(this);
            }
            else if (!_server.IsEnabled && _registration is not null)
            {
                _registration.Dispose();
                _registration = null;
            }
        }
    }
}
