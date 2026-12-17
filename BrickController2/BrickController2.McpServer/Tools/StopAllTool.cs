// Tool stop_all: sets every output channel of every connected device to 0.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Emergency stop: best effort per channel, one failing device does not stop the others.
/// </summary>
public sealed class StopAllTool : IMcpTool
{
    private readonly IDeviceManager _deviceManager;
    private readonly OutputTracker _outputs;

    /// <summary>
    /// Creates the tool.
    /// </summary>
    /// <param name="deviceManager">Source of the devices.</param>
    /// <param name="outputs">Remembers the zero values that were set.</param>
    public StopAllTool(IDeviceManager deviceManager, OutputTracker outputs)
    {
        _deviceManager = deviceManager;
        _outputs = outputs;
    }

    /// <inheritdoc />
    public string Name => "stop_all";

    /// <inheritdoc />
    public string Description => "Stops all motors: sets every output channel of every connected device to 0. Best effort; errors are listed.";

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <inheritdoc />
    public JsonObject CreateInputSchema() => Schema.Object([]);

    /// <inheritdoc />
    public Task<JsonObject> ExecuteAsync(ToolArguments arguments, CancellationToken cancellationToken)
    {
        var stopped = new JsonArray();
        var errors = new JsonArray();

        var devices = ToolJson.Snapshot(_deviceManager.Devices)
            .Where(d => d.DeviceState == DeviceState.Connected && d.HasOutputChannel);
        foreach (var device in devices)
        {
            var channels = new JsonArray();
            for (var channel = 0; channel < device.NumberOfChannels; channel++)
            {
                try
                {
                    device.SetOutput(channel, 0F);
                    _outputs.Set(device.Id, channel, 0F);
                    channels.Add(channel);
                }
                catch (Exception ex)
                {
                    errors.Add(new JsonObject { ["deviceId"] = device.Id, ["channel"] = channel, ["error"] = ex.Message });
                }
            }

            stopped.Add(new JsonObject { ["deviceId"] = device.Id, ["channels"] = channels });
        }

        return Task.FromResult(new JsonObject { ["stopped"] = stopped, ["errors"] = errors });
    }
}
