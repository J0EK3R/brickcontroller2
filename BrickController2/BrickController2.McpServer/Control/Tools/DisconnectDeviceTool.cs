// Tool disconnect_device: stops and disconnects a device that MCP connected.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Zeroes all channels directly, cancels the leases and then disconnects through the UI thread (the device itself sends
/// its stop and session end telegrams). Idempotent for devices that are already disconnected.
/// </summary>
public sealed class DisconnectDeviceTool : ControlToolBase
{
    private static readonly string[] Properties = ["deviceId", "timeoutMs"];
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public DisconnectDeviceTool(ControlGate gate, IDeviceManager devices, ControlSession session, TimeProvider time)
        : base(gate, devices, session)
    {
        _time = time;
    }

    /// <inheritdoc />
    public override string Name => "disconnect_device";

    /// <inheritdoc />
    public override string Description =>
        "Stops all channels and disconnects a device that was connected with connect_device (needs 'allow control'). Not allowed for connections of the app. "
        + "Idempotent: an already disconnected device answers wasConnected=false. "
        + "A connect_device that is still running for the device is cancelled first (cancelledConnect=true).";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object(
        ["deviceId"],
        ("deviceId", ControlSchema.Text("Device id from list_devices.")),
        ("timeoutMs", ControlSchema.Integer("How long to wait for the disconnect.", 1000, 10000, 8000)));

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var args = ControlArgs.From(arguments, Properties);
        var device = FindDevice(args.GetRequiredString("deviceId"));
        var timeoutMs = args.GetInt("timeoutMs", 8000, 1000, 10000);

        // A connect_device that is still running (e.g. the device is Disconnected in the pause between two attempts)
        // is cancelled first and awaited: it cleans up after itself, so the device cannot end up connected afterwards.
        var started = _time.GetTimestamp();
        var pending = await Session.CancelConnectAsync(device, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken);
        if (pending == PendingCancelResult.TimedOut)
        {
            throw ControlErrors.Make(ControlErrors.DisconnectTimeout, $"The running connect did not end within {timeoutMs} ms after it was cancelled (deviceState {device.DeviceState}).");
        }

        var cancelledConnect = pending == PendingCancelResult.Cancelled;
        if (device.DeviceState == DeviceState.Disconnected)
        {
            return Result(device, false, [], _time.GetElapsedTime(started), cancelledConnect);
        }

        if (Session.GetOwned(device) is null)
        {
            throw ControlErrors.Make(ControlErrors.NotOwned, $"Device '{device.Id}' is connected by the app, not by MCP.");
        }

        var outcome = await Session.ReleaseAsync(device, "tool", TimeSpan.FromMilliseconds(timeoutMs), cancellationToken, _time.GetElapsedTime(started));
        if (outcome.UiUnavailable)
        {
            throw ControlErrors.Make(ControlErrors.UiUnavailable, "The UI thread did not start the disconnect; the outputs are stopped but the device is still connected.");
        }

        if (outcome.TimedOut)
        {
            throw ControlErrors.Make(ControlErrors.DisconnectTimeout, $"The disconnect did not finish within {timeoutMs} ms (deviceState {outcome.State}); it keeps closing in the background.");
        }

        return Result(device, true, outcome.StoppedChannels, _time.GetElapsedTime(started), cancelledConnect);
    }

    private static JsonObject Result(Device device, bool wasConnected, System.Collections.Generic.IReadOnlyList<int> stopped, TimeSpan elapsed, bool cancelledConnect = false)
    {
        var json = new JsonObject
        {
            ["deviceId"] = device.Id,
            ["wasConnected"] = wasConnected,
            ["deviceState"] = device.DeviceState.ToString(),
            ["stoppedChannels"] = new JsonArray(stopped.Select(c => (JsonNode)c).ToArray()),
            ["elapsedMs"] = (long)elapsed.TotalMilliseconds,
        };
        if (cancelledConnect)
        {
            // a connect_device of this device was still running and was cancelled by this call
            json["cancelledConnect"] = true;
        }

        return json;
    }
}
