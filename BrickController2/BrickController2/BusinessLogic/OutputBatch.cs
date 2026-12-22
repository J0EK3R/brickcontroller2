using BrickController2.DeviceManagement;
using System.Collections.Generic;
using System.Linq;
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
    /// Devices that share one telegram (<see cref="Device.SharedOutputLock"/>) are set together while holding
    /// the lock of that telegram, so the telegram is sent with the outputs of all of them. Only one such lock is
    /// held at a time.
    /// The observers are informed after that lock was released.
    /// </summary>
    public void Apply()
    {
        if (_batches is null)
        {
            return;
        }

        var batches = _batches;
        _batches = null;

        foreach (var devicesSharingLock in batches.ToLookup(b => b.Key.SharedOutputLock))
        {
            if (devicesSharingLock.Key is null)
            {
                // own telegram: no lock needed, set and publish per device
                foreach (var (device, outputs) in devicesSharingLock)
                {
                    device.ApplyOutputs(CollectionsMarshal.AsSpan(outputs));
                }
            }
            else
            {
                // shared telegram: set under its lock, publish only after the lock was released
                lock (devicesSharingLock.Key)
                {
                    foreach (var (device, outputs) in devicesSharingLock)
                    {
                        device.SetOutputs(CollectionsMarshal.AsSpan(outputs));
                    }
                }

                foreach (var (device, outputs) in devicesSharingLock)
                {
                    PublishOutputs(device, outputs);
                }
            }
        }
    }

    /// <summary>
    /// Informs the output observers of every output of the device, in order.
    /// </summary>
    /// <param name="device">The device the outputs were set on.</param>
    /// <param name="outputs">The outputs that were set.</param>
    private static void PublishOutputs(Device device, List<ChannelOutput> outputs)
    {
        foreach (var output in outputs)
        {
            DeviceOutputObservers.Publish(device, output.Channel, output.Value);
        }
    }
}
