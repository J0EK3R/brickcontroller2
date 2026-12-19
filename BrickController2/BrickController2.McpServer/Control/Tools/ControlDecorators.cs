// Decorators that make the stage 1 tools aware of the control features (no edit of the stage 1 classes).
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Forwards everything to the decorated tool; derived decorators change only <see cref="ExecuteAsync"/>.
/// </summary>
public abstract class ToolDecoratorBase : IMcpTool
{
    /// <summary>
    /// Creates the decorator.
    /// </summary>
    /// <param name="inner">The decorated tool.</param>
    protected ToolDecoratorBase(IMcpTool inner)
    {
        Inner = inner;
    }

    /// <summary>
    /// The decorated tool.
    /// </summary>
    protected IMcpTool Inner { get; }

    /// <inheritdoc />
    public string Name => Inner.Name;

    /// <inheritdoc />
    public virtual string Description => Inner.Description;

    /// <inheritdoc />
    public bool IsReadOnly => Inner.IsReadOnly;

    /// <inheritdoc />
    public bool IsAudited => Inner.IsAudited;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Inner.CreateInputSchema();

    /// <inheritdoc />
    public abstract Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken);
}

/// <summary>
/// <c>app_info</c>: shows the real effective switches and the control state instead of the fixed false values.
/// </summary>
public sealed class ControlAppInfoToolDecorator : ToolDecoratorBase
{
    private readonly IMcpControlSettings _settings;
    private readonly ControlSession _session;
    private readonly OutputLeaseManager _leases;
    private readonly RawAdvertiser _advertiser;

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    public ControlAppInfoToolDecorator(IMcpTool inner, IMcpControlSettings settings, ControlSession session, OutputLeaseManager leases, RawAdvertiser advertiser)
        : base(inner)
    {
        _settings = settings;
        _session = session;
        _leases = leases;
        _advertiser = advertiser;
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var json = await Inner.ExecuteAsync(arguments, cancellationToken);
        if (json["mcp"] is JsonObject mcp)
        {
            mcp["allowControl"] = _settings.AllowControl;
            mcp["allowRaw"] = _settings.EffectiveRaw;
            mcp["control"] = new JsonObject
            {
                ["ownedDevices"] = new JsonArray(_session.OwnedDeviceIds().Select(id => (JsonNode)id).ToArray()),
                ["activeLeases"] = _leases.LeaseCount,
                ["rawHolds"] = _leases.HoldCount,
                ["advertising"] = _advertiser.IsActive,
                ["probe"] = _session.Probe.IsAvailable ? "ui" : "none",
            };
        }

        return json;
    }
}

/// <summary>
/// <c>stop_all</c>: after the inner zeroing also cancels all leases and raw holds (and sends the raw stop telegram).
/// </summary>
public sealed class ControlStopAllToolDecorator : ToolDecoratorBase
{
    private readonly ControlSession _session;

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    public ControlStopAllToolDecorator(IMcpTool inner, ControlSession session)
        : base(inner)
    {
        _session = session;
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        // The stop must happen even when the inner tool throws.
        JsonObject? json = null;
        try
        {
            json = await Inner.ExecuteAsync(arguments, cancellationToken);
        }
        finally
        {
            var cancelled = _session.EmergencyStop("stop_all");
            if (json is not null)
            {
                json["leasesCancelled"] = cancelled;
            }
        }

        return json!;
    }
}

/// <summary>
/// <c>get_outputs</c>: <c>lastTelegram</c> becomes the last complete drive message the device wrote (never the ACK byte or the
/// heartbeat), the old value moves to <c>lastWrite</c>; adds owner, leases and raw hold.
/// </summary>
public sealed class ControlOutputsToolDecorator : ToolDecoratorBase
{
    private readonly IDeviceManager _devices;
    private readonly ConnectionRegistry _registry;
    private readonly OutputLeaseManager _leases;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    public ControlOutputsToolDecorator(IMcpTool inner, IDeviceManager devices, ConnectionRegistry registry, OutputLeaseManager leases, TimeProvider time)
        : base(inner)
    {
        _devices = devices;
        _registry = registry;
        _leases = leases;
        _time = time;
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var json = await Inner.ExecuteAsync(arguments, cancellationToken);
        if (json["devices"] is not JsonArray array)
        {
            return json;
        }

        var devices = ToolJson.Snapshot(_devices.Devices);
        foreach (var node in array.OfType<JsonObject>())
        {
            var device = devices.FirstOrDefault(d => string.Equals(d.Id, node["deviceId"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase));
            if (device is not null)
            {
                Enrich(node, device);
            }
        }

        return json;
    }

    private void Enrich(JsonObject node, Device device)
    {
        var entry = _registry.Get(device.Address);
        var live = device.DeviceState != DeviceState.Disconnected;
        var wrapper = live ? entry?.Wrapper : null;

        // The old value (last write of any kind) stays available as lastWrite.
        node["lastWrite"] = node["lastTelegram"]?.DeepClone();
        if (wrapper?.Framer is { } framer)
        {
            node["lastTelegram"] = framer.LastDrive is { } drive
                ? new JsonObject
                {
                    ["ts"] = ToolJson.Timestamp(drive.Timestamp),
                    ["hex"] = ToolJson.Hex(drive.Bytes),
                    ["ascii"] = drive.Ascii,
                    ["kind"] = "drive",
                    ["command"] = drive.Command.ToString(),
                }
                : null;
        }

        var owned = live && entry is not null ? entry.Owner : (ConnectionOwner?)null;
        node["owner"] = owned is null ? null : owned == ConnectionOwner.Mcp ? "mcp" : "app";
        var now = _time.GetUtcNow();
        node["leases"] = new JsonArray(_leases.GetLeases(device.Id).Select(l => (JsonNode)new JsonObject
        {
            ["channel"] = l.Channel,
            ["value"] = l.Value,
            ["remainingMs"] = (long)Math.Max(0, (l.Deadline - now).TotalMilliseconds),
            ["onExpiry"] = l.Servo ? "centre" : "zero",
        }).ToArray());
        node["rawHold"] = _leases.GetRawHold(device.Id) is { } hold ? new JsonObject { ["remainingMs"] = (long)Math.Max(0, (hold.Deadline - now).TotalMilliseconds) } : null;
    }
}
