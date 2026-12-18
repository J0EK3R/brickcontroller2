// Tool set_device_settings: changes device settings like the save button of the device settings page.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;
using BrickController2.Settings;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Changes one or more settings of a device (for example <c>MKH4MoveSpeed</c>). All or nothing: every entry is validated
/// against the stored type first, then one single <c>Device.UpdateDeviceSettingsAsync</c> call persists and applies them.
/// The answer holds the exact old and new values so a test can restore the original. The call needs no UI thread (the core
/// method only takes the device lock, writes the repository and lets the device apply the values), so it runs on the
/// calling thread.
/// </summary>
public sealed class SetDeviceSettingsTool : ControlToolBase
{
    private const int MaxEntries = 32;
    private static readonly string[] Properties = ["deviceId", "settings"];

    private readonly OutputLeaseManager _leases;
    private readonly RawSender _raw;
    private readonly ControlAudit _audit;
    private readonly CalibrationGuard _guard;

    // Read-validate-write is one unit: the device lock of the core only covers the write itself.
    private readonly SemaphoreSlim _serial = new(1, 1);

    /// <summary>
    /// Creates the tool.
    /// </summary>
    public SetDeviceSettingsTool(ControlGate gate, IDeviceManager devices, ControlSession session, OutputLeaseManager leases, RawSender raw, ControlAudit audit, CalibrationGuard guard)
        : base(gate, devices, session)
    {
        _leases = leases;
        _raw = raw;
        _audit = audit;
        _guard = guard;
    }

    /// <inheritdoc />
    public override string Name => "set_device_settings";

    /// <inheritdoc />
    public override string Description =>
        "Changes device settings like the save button of the settings page (needs 'allow control'). All or nothing; names and exact values as get_device shows them "
        + "(use 'raw'): bool = true/false, enum = member name, percent = number 0..100 (not clamped), double = number. The answer has old and new per setting, pass 'old' back to restore. "
        + "A disconnected device applies the values at the next connect, an MCP-connected device applies them live. Refused with device_in_use when the app uses the device "
        + "and device_busy while a set_output lease, a raw hold or a connect/disconnect is running.";

    /// <inheritdoc />
    public override JsonObject CreateInputSchema()
    {
        var schema = ControlSchema.Object(["deviceId"], ("deviceId", ControlSchema.Text("Device id from list_devices.")));

        // Hand-built: ControlSchema.Object forbids additional properties, but the names of the settings are the properties here.
        schema["properties"]!["settings"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = $"Setting name -> new value (1..{MaxEntries} entries, names exactly as in get_device).",
            ["minProperties"] = 1,
            ["maxProperties"] = MaxEntries,
            ["additionalProperties"] = new JsonObject { ["type"] = new JsonArray("boolean", "number", "string") },
        };
        schema["required"] = new JsonArray("deviceId", "settings");
        return schema;
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        Gate.RequireControl();
        var args = ControlArgs.From(arguments, Properties);
        var device = FindDevice(args.GetRequiredString("deviceId"));
        var requested = RequireSettingsObject(arguments.Raw["settings"]);
        if (!device.HasSettings)
        {
            throw ControlErrors.Make(ControlErrors.Unsupported, $"Device '{device.Id}' has no settings.");
        }

        await _serial.WaitAsync(cancellationToken);
        try
        {
            var plan = BuildPlan(device, requested);
            await CheckDeviceStateAsync(device, cancellationToken);
            var applied = await WriteAsync(device, plan);
            return Describe(device, plan, applied);
        }
        finally
        {
            _serial.Release();
        }
    }

    // The settings argument must be an object with 1..32 entries.
    private static JsonObject RequireSettingsObject(JsonNode? node)
    {
        if (node is not JsonObject settings)
        {
            throw new McpArgumentException("Argument 'settings' is required and must be an object (setting name -> value).");
        }

        int count;
        try
        {
            // JsonObject builds its property table lazily: a duplicate name ({"a":1,"a":2}) only surfaces here, as an
            // ArgumentException. Touch the table once now so the error is a clean argument error.
            count = settings.Count;
        }
        catch (ArgumentException)
        {
            throw new McpArgumentException("Argument 'settings' must not contain the same setting name twice.");
        }

        return count is < 1 or > MaxEntries
            ? throw new McpArgumentException($"Argument 'settings' needs 1 to {MaxEntries} entries.")
            : settings;
    }

    // Step A: validates every entry against the live settings; nothing is written here.
    private static List<PlannedChange> BuildPlan(Device device, JsonObject requested)
    {
        var current = device.CurrentSettings.ToList();
        var plan = new List<PlannedChange>();
        foreach (var (name, node) in requested)
        {
            var stored = current.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal))
                ?? throw new McpArgumentException($"Unknown setting '{name}'. Known: {string.Join(", ", current.Select(s => s.Name))}.");
            var value = SettingCodec.Parse(stored, node);
            plan.Add(new PlannedChange(stored, stored.Value, value));
        }

        return plan;
    }

    // Applies the state rules: no connect/disconnect in flight, the app does not use the device, no running motion.
    private async Task CheckDeviceStateAsync(Device device, CancellationToken token)
    {
        var state = device.DeviceState;
        if (state is not (DeviceState.Connected or DeviceState.Disconnected))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is {state}; try again in a moment.");
        }

        if (state == DeviceState.Connected && Session.GetOwned(device) is null)
        {
            throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is connected by the app, not by MCP; its settings are left alone.");
        }

        if (_guard.IsCalibrating(device.Id))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being calibrated; try again in a moment.");
        }

        if (_leases.GetLeases(device.Id).Count > 0 || _leases.GetRawHold(device.Id) is not null || _raw.IsBusy(device))
        {
            throw ControlErrors.Make(ControlErrors.DeviceBusy, $"Device '{device.Id}' is being driven (set_output lease or raw hold); set_output 0 or stop_all first.");
        }

        var inUse = await Session.DevicesInUseAsync(token);
        if (inUse.Contains(device.Id))
        {
            throw ControlErrors.Make(ControlErrors.DeviceInUse, $"Device '{device.Id}' is open on a page or used by a creation in the app.");
        }
    }

    // Step B: one core call with the changed entries only; on failure the in-memory values are put back.
    private async Task<string> WriteAsync(Device device, List<PlannedChange> plan)
    {
        var changed = plan.Where(c => c.Changed).ToList();
        if (changed.Count == 0)
        {
            return "none";
        }

        try
        {
            await device.UpdateDeviceSettingsAsync(changed.Select(c => new NamedSetting { Name = c.Setting.Name, Value = c.New }).ToList());
        }
        catch (Exception ex)
        {
            // The core changed the stored objects before it wrote the repository and does not roll back.
            foreach (var change in changed)
            {
                change.Setting.Value = change.Old;
            }

            _audit.Warning($"set_device_settings dev={device.Id} failed {ex.GetType().Name}: {ex.Message}");
            throw ControlErrors.Make(ControlErrors.SettingsFailed, $"The settings may be partly saved ({ex.Message}). The values in memory were restored, but the database may already hold the new ones: read them again with get_device; if the device applied part of them, reconnect it.");
        }

        _audit.Info($"set_device_settings dev={device.Id} {string.Join(", ", changed.Select(c => $"{c.Setting.Name} {SettingCodec.ToDisplay(c.Old)}->{SettingCodec.ToDisplay(c.New)}"))}");
        return device.DeviceState == DeviceState.Connected ? "live" : "next_connect";
    }

    private static JsonObject Describe(Device device, List<PlannedChange> plan, string applied) => new()
    {
        ["deviceId"] = device.Id,
        ["deviceState"] = device.DeviceState.ToString(),
        ["applied"] = applied,
        ["changed"] = plan.Any(c => c.Changed),
        ["settings"] = new JsonArray(plan.Select(c => (JsonNode)new JsonObject
        {
            ["name"] = c.Setting.Name,
            ["kind"] = SettingCodec.KindName(SettingCodec.KindOf(c.Setting)),
            ["old"] = SettingCodec.ToRaw(c.Old),
            ["new"] = SettingCodec.ToRaw(c.New),
            ["oldDisplay"] = SettingCodec.ToDisplay(c.Old),
            ["newDisplay"] = SettingCodec.ToDisplay(c.New),
            ["changed"] = c.Changed,
        }).ToArray()),
    };

    // One validated entry: the stored setting, its value before, and the converted new value.
    private sealed record PlannedChange(NamedSetting Setting, object Old, object New)
    {
        public bool Changed => !Equals(Old, New);
    }
}
