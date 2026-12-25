using System;
using System.Threading.Tasks;

namespace BrickController2.DeviceManagement.PowerFunctions
{
    internal interface IPowerFunctionsManager
    {
        Task<DeviceConnectionResult> ConnectDevice(PowerFunctionsDevice device);
        Task DisconnectDevice(PowerFunctionsDevice device);

        void SetOutput(PowerFunctionsDevice device, int channel, int value);

        /// <summary>
        /// Sets several outputs of a device at once, so both channels of one IR packet are updated together.
        /// </summary>
        /// <param name="device">The device the outputs belong to.</param>
        /// <param name="outputs">The channel and (already scaled) value pairs, applied in the given order.</param>
        void SetOutputs(PowerFunctionsDevice device, ReadOnlySpan<(int Channel, int Value)> outputs);
    }
}
