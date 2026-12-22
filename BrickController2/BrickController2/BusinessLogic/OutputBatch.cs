using BrickController2.DeviceManagement;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BrickController2.BusinessLogic;

/// <summary>
/// Collects the outputs that belong together (e.g. all outputs of one input event or of one sequence tick)
/// and hands them to every affected device as one batch.
/// </summary>
internal sealed class OutputBatch
{
    // outputs grouped per device, created when the first output is added
    private Dictionary<Device, List<ChannelOutput>>? _batches;

    /// <summary>
    /// Adds an output to the batch of the given device. The outputs of a device are kept in the order they were added.
    /// </summary>
    /// <param name="device">The device the output belongs to.</param>
    /// <param name="channel">The output channel.</param>
    /// <param name="value">The output value.</param>
    public void Add(Device device, int channel, float value)
    {
        _batches ??= [];
        if (!_batches.TryGetValue(device, out var outputs))
        {
            outputs = [];
            _batches.Add(device, outputs);
        }
        outputs.Add(new ChannelOutput(channel, value));
    }

    /// <summary>
    /// Sets the collected outputs, one <see cref="Device.ApplyOutputs"/> call per device, and empties the batch.
    /// </summary>
    public void Apply()
    {
        if (_batches is null)
        {
            return;
        }

        var batches = _batches;
        _batches = null;

        foreach (var (device, outputs) in batches)
        {
            device.ApplyOutputs(CollectionsMarshal.AsSpan(outputs));
        }
    }
}
