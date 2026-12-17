// Decorator of get_device: adds the exact, machine readable form of every setting.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;
using BrickController2.Settings;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// <c>get_device</c>: every entry of <c>settings</c> keeps its fields (<c>value</c> is still the display form, "63%") and gets
/// <c>kind</c>, <c>raw</c> (exact value, usable as input of <c>set_device_settings</c>), <c>options</c> (enum names) and
/// <c>min</c>/<c>max</c> (percent).
/// </summary>
public sealed class ControlGetDeviceToolDecorator : ToolDecoratorBase
{
    private readonly IDeviceManager _devices;

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    public ControlGetDeviceToolDecorator(IMcpTool inner, IDeviceManager devices)
        : base(inner)
    {
        _devices = devices;
    }

    /// <inheritdoc />
    public override async Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var json = await Inner.ExecuteAsync(arguments, cancellationToken);
        var id = json["id"]?.GetValue<string>();
        var device = ToolJson.Snapshot(_devices.Devices).FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        if (device is null || json["settings"] is not JsonArray array)
        {
            return json;
        }

        var current = device.CurrentSettings.ToList();
        foreach (var node in array.OfType<JsonObject>())
        {
            var setting = current.FirstOrDefault(s => s.Name == node["name"]?.GetValue<string>());
            if (setting is not null)
            {
                Enrich(node, setting);
            }
        }

        return json;
    }

    // Adds the additive fields to one setting entry.
    private static void Enrich(JsonObject node, NamedSetting setting)
    {
        var kind = SettingCodec.KindOf(setting);
        node["kind"] = SettingCodec.KindName(kind);
        node["raw"] = SettingCodec.ToRaw(setting.Value);
        if (kind == SettingKind.Enum)
        {
            node["options"] = new JsonArray(SettingCodec.Options(setting).Select(o => (JsonNode)o).ToArray());
        }
        else if (kind == SettingKind.Percent)
        {
            node["min"] = (double)Percent.MinValue;
            node["max"] = (double)Percent.MaxValue;
        }
    }
}
