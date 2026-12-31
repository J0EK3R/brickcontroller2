// ManualConnectionService: connects devices for hand testing on the device page, with idle and circuit supervision.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Linux.UsbStick;
using Microsoft.Extensions.Logging;

namespace BrickController2.Web.Services;

/// <summary>
/// The outcome of a manual connect: the result of the device and, when the USB stick is the reason it failed, which refusal it was.
/// </summary>
/// <param name="Result">The connection result of the device.</param>
/// <param name="StickRefusal">Set when every set of the stick was in use and the device ended without advertiser.</param>
public sealed record ManualConnectResult(DeviceConnectionResult Result, StickRefusal StickRefusal);

/// <summary>
/// Holds the connections opened from the device page. A connection ends on request, after an idle timeout or when the
/// browser circuit that opened it is gone, and always sets all outputs to zero first.
/// </summary>
public sealed class ManualConnectionService : IAsyncDisposable
{
    private sealed class Entry(Device device, string owner)
    {
        public Device Device { get; } = device;
        public string Owner { get; } = owner;
        public DateTime LastTouch { get; set; } = DateTime.UtcNow;
    }

    private readonly ICircuitRegistry _circuits;
    private readonly ILogger<ManualConnectionService> _logger;
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _supervisor;

    /// <summary>
    /// Creates the service and starts its supervision loop.
    /// </summary>
    public ManualConnectionService(ICircuitRegistry circuits, ILogger<ManualConnectionService> logger)
    {
        _circuits = circuits;
        _logger = logger;
        _supervisor = Task.Run(SuperviseAsync);
    }

    /// <summary>
    /// Time without interaction after which a connection is closed.
    /// </summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Time between zeroing the outputs and disconnecting, so the device's output loop can still send the zero.
    /// </summary>
    public TimeSpan OutputFlushDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Interval of the supervision loop.
    /// </summary>
    public TimeSpan SuperviseInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// True when the service holds a connection for the device.
    /// </summary>
    public bool IsHeld(Device device) => _entries.ContainsKey(device.Id);

    /// <summary>
    /// Connects a device (all channels as normal motors) and starts its output processing.
    /// </summary>
    /// <param name="device">Device to connect.</param>
    /// <param name="ownerCircuit">Circuit id of the browser that asks.</param>
    /// <param name="channelConfigurations">Channel configuration (servo / stepper test); null = every channel a normal motor.</param>
    /// <param name="startOutputProcessing">Whether the device's output processing runs (needed for servo and stepper).</param>
    /// <returns>The connection result of the device.</returns>
    public async Task<DeviceConnectionResult> ConnectAsync(Device device, string ownerCircuit, IReadOnlyList<ChannelConfiguration>? channelConfigurations = null, bool startOutputProcessing = true)
        => (await ConnectDetailedAsync(device, ownerCircuit, channelConfigurations, startOutputProcessing).ConfigureAwait(false)).Result;

    /// <summary>
    /// Like <see cref="ConnectAsync"/>, and says whether the USB stick was the reason a failed connect failed. The refusal is
    /// observed in the async flow of THIS connect only, so a device that failed earlier or at the same time elsewhere cannot
    /// give this one a wrong reason.
    /// </summary>
    /// <param name="device">Device to connect.</param>
    /// <param name="ownerCircuit">Circuit id of the browser that asks.</param>
    /// <param name="channelConfigurations">Channel configuration (servo / stepper test); null = every channel a normal motor.</param>
    /// <param name="startOutputProcessing">Whether the device's output processing runs (needed for servo and stepper).</param>
    /// <returns>The connection result and the refusal of the stick, if it was one.</returns>
    public async Task<ManualConnectResult> ConnectDetailedAsync(Device device, string ownerCircuit, IReadOnlyList<ChannelConfiguration>? channelConfigurations = null, bool startOutputProcessing = true)
    {
        var channels = channelConfigurations ?? Enumerable.Range(0, device.NumberOfChannels)
            .Select(channel => new ChannelConfiguration { Channel = channel, ChannelOutputType = ChannelOutputType.NormalMotor })
            .ToArray();

        _entries[device.Id] = new Entry(device, ownerCircuit);
        using var attempt = StickConnectAttempt.Begin();
        var result = await device.ConnectAsync(false, OnDisconnected, channels, startOutputProcessing, true, _stop.Token).ConfigureAwait(false);
        if (result != DeviceConnectionResult.Ok)
        {
            _entries.TryRemove(device.Id, out _);
        }

        return new ManualConnectResult(result, result == DeviceConnectionResult.Ok ? StickRefusal.None : attempt.Refusal);
    }

    /// <summary>
    /// Zeroes all outputs and disconnects the device.
    /// </summary>
    public async Task DisconnectAsync(Device device)
    {
        _entries.TryRemove(device.Id, out _);
        await ReleaseAsync(device).ConfigureAwait(false);
    }

    /// <summary>
    /// Disconnects every held device (used before a play session takes over).
    /// </summary>
    public async Task DisconnectAllAsync()
    {
        foreach (var entry in _entries.Values.ToArray())
        {
            await DisconnectAsync(entry.Device).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sets one output and refreshes the idle timer.
    /// </summary>
    public void SetOutput(Device device, int channel, float value)
    {
        if (_entries.TryGetValue(device.Id, out var entry))
        {
            entry.LastTouch = DateTime.UtcNow;
            device.SetOutput(channel, value);
        }
    }

    /// <summary>
    /// Applies one output like a controller button would (servo and stepper tests) and refreshes the idle timer.
    /// </summary>
    public void ApplyOutput(Device device, int channel, float value)
    {
        if (_entries.TryGetValue(device.Id, out var entry))
        {
            entry.LastTouch = DateTime.UtcNow;
            device.ApplyOutput(channel, value);
        }
    }

    /// <summary>
    /// Refreshes the idle timer of a device.
    /// </summary>
    public void Touch(Device device)
    {
        if (_entries.TryGetValue(device.Id, out var entry))
        {
            entry.LastTouch = DateTime.UtcNow;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _supervisor.ConfigureAwait(false);
        await DisconnectAllAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Callback of the device when the link drops by itself.
    /// </summary>
    private void OnDisconnected(Device device) => _entries.TryRemove(device.Id, out _);

    /// <summary>
    /// Zero all channels, then disconnect; errors are logged, never thrown.
    /// </summary>
    private async Task ReleaseAsync(Device device)
    {
        try
        {
            for (var channel = 0; channel < device.NumberOfChannels; channel++)
            {
                device.SetOutput(channel, 0);
            }

            await Task.Delay(OutputFlushDelay).ConfigureAwait(false);
            await device.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Releasing {Device} failed", device.Name);
        }
    }

    /// <summary>
    /// Closes connections that are idle or whose browser circuit is gone.
    /// </summary>
    private async Task SuperviseAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(SuperviseInterval, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            foreach (var entry in _entries.Values.ToArray())
            {
                var idle = DateTime.UtcNow - entry.LastTouch > IdleTimeout;
                if (idle || !_circuits.IsAlive(entry.Owner))
                {
                    _logger.LogInformation("Closing manual connection to {Device} ({Reason})", entry.Device.Name, idle ? "idle" : "browser gone");
                    await DisconnectAsync(entry.Device).ConfigureAwait(false);
                }
            }
        }
    }
}
