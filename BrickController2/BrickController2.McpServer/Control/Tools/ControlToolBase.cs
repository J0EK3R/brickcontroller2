// Shared parts of the four control tools.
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
/// Base of the control tools: device lookup and ownership checks with the stable error codes.
/// </summary>
public abstract class ControlToolBase : IMcpTool
{
    /// <summary>
    /// Creates the base.
    /// </summary>
    /// <param name="gate">Policy gate.</param>
    /// <param name="devices">Source of the devices.</param>
    /// <param name="session">Control session.</param>
    protected ControlToolBase(ControlGate gate, IDeviceManager devices, ControlSession session)
    {
        Gate = gate;
        Devices = devices;
        Session = session;
    }

    /// <inheritdoc />
    public abstract string Name { get; }

    /// <inheritdoc />
    public abstract string Description { get; }

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <summary>
    /// The policy gate.
    /// </summary>
    protected ControlGate Gate { get; }

    /// <summary>
    /// The device manager.
    /// </summary>
    protected IDeviceManager Devices { get; }

    /// <summary>
    /// The control session.
    /// </summary>
    protected ControlSession Session { get; }

    /// <inheritdoc />
    public abstract JsonObject CreateInputSchema();

    /// <inheritdoc />
    public abstract Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken);

    /// <summary>
    /// Finds a device by id (case-insensitive).
    /// </summary>
    /// <param name="deviceId">Id from <c>list_devices</c>.</param>
    protected Device FindDevice(string deviceId)
        => ToolJson.Snapshot(Devices.Devices).FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase))
            ?? throw ControlErrors.Make(ControlErrors.UnknownDevice, $"No device with id '{deviceId}'.");

    /// <summary>
    /// Requires a connected device that MCP owns.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <returns>The MCP connection entry.</returns>
    protected ConnectionEntry RequireOwnedConnection(Device device)
    {
        if (device.DeviceState != DeviceState.Connected)
        {
            throw ControlErrors.Make(ControlErrors.NotConnected, $"Device '{device.Id}' is not connected ({device.DeviceState}). Use connect_device first.");
        }

        return Session.GetOwned(device)
            ?? throw ControlErrors.Make(ControlErrors.NotOwned, $"Device '{device.Id}' is connected by the app, not by MCP; MCP only drives connections it created itself.");
    }

    /// <summary>
    /// Describes the channel plan of a connection.
    /// </summary>
    /// <param name="plan">The plan.</param>
    protected static JsonArray DescribePlan(ChannelPlan plan) => new(plan.Channels.Select(c => c.Kind == ChannelKind.Servo
        ? (JsonNode)new JsonObject { ["channel"] = c.Channel, ["type"] = "servo", ["maxServoAngle"] = c.MaxServoAngle, ["servoBaseAngle"] = c.ServoBaseAngle }
        : new JsonObject { ["channel"] = c.Channel, ["type"] = "motor" }).ToArray());
}
