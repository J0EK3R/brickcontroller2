// Tool list_creations: the stored creations with their devices and sequences.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Creations.Tools;

/// <summary>
/// Lists the creations: id, name, profiles, the devices they use (and whether those exist), the sequences they play (and
/// whether those exist) and whether an editor or the player has them open.
/// </summary>
public sealed class ListCreationsTool : CreationToolBase
{
    /// <summary>
    /// Creates the tool.
    /// </summary>
    public ListCreationsTool(ControlGate gate, CreationGateway gateway) : base(gate, gateway)
    {
    }

    /// <inheritdoc />
    public override string Name => "list_creations";

    /// <inheritdoc />
    public override string Description =>
        "Lists the stored creations (read-only, no 'allow control' needed): id, name, profiles[] (id, name, events, actions), devices[] (id, exists, name when stored), "
        + "sequences[] (name, exists: false = the action points to a sequence that is gone) and inUse {editor, player} (null when the open pages cannot be read). "
        + "Use export_creations for the full content, validate_creation for problems.";

    /// <inheritdoc />
    public override bool IsReadOnly => true;

    /// <inheritdoc />
    protected override string[] Properties => [];

    /// <inheritdoc />
    public override JsonObject CreateInputSchema() => ControlSchema.Object([]);

    /// <inheritdoc />
    protected override Task<JsonObject> RunAsync(ControlArgs args, CancellationToken token) => Gateway.RunAsync(
        scope =>
        {
            var devices = ToolJson.Snapshot(scope.Devices.Devices).ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);
            var sequenceNames = CreationQueries.SequenceNames(scope.Manager.Sequences);
            var items = scope.Manager.Creations.Select(c => Describe(c, devices, sequenceNames, scope.Open));
            return Task.FromResult(new JsonObject { ["creations"] = new JsonArray(items.ToArray()) });
        },
        needOpenItems: false,
        token);

    private static JsonNode Describe(Creation creation, Dictionary<string, Device> devices, IReadOnlySet<string> sequenceNames, UiOpenItems? open)
    {
        var actions = creation.ControllerProfiles.SelectMany(p => p.ControllerEvents).SelectMany(e => e.ControllerActions).ToList();
        return new JsonObject
        {
            ["id"] = creation.Id,
            ["name"] = creation.Name,
            ["profiles"] = new JsonArray(creation.ControllerProfiles.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p.Id,
                ["name"] = p.Name,
                ["events"] = p.ControllerEvents.Count,
                ["actions"] = p.ControllerEvents.Sum(e => e.ControllerActions.Count),
            }).ToArray()),
            ["devices"] = new JsonArray(actions.Select(a => a.DeviceId).Distinct(StringComparer.OrdinalIgnoreCase).Select(id => (JsonNode)DescribeDevice(id, devices)).ToArray()),
            ["sequences"] = new JsonArray(actions.Where(CreationQueries.UsesSequence).Select(a => a.SequenceName).Distinct(StringComparer.Ordinal)
                .Select(n => (JsonNode)new JsonObject { ["name"] = n, ["exists"] = sequenceNames.Contains(n) }).ToArray()),
            ["inUse"] = open is null ? null : new JsonObject { ["editor"] = open.EditedCreationIds.Contains(creation.Id), ["player"] = open.PlayedCreationIds.Contains(creation.Id) },
        };
    }

    private static JsonObject DescribeDevice(string id, Dictionary<string, Device> devices)
    {
        var json = new JsonObject { ["id"] = id, ["exists"] = devices.ContainsKey(id) };
        if (devices.TryGetValue(id, out var device))
        {
            json["name"] = device.Name;
        }

        return json;
    }
}
