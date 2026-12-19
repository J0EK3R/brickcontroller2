namespace BrickController2.DeviceManagement
{
    /// <summary>
    /// Receives the output values that are applied to device channels by the playback of creations
    /// (controller input, sequences) and by the manual test controls of the device page and the channel setup page.
    /// Register an implementation with <see cref="DeviceOutputObservers.Add"/>.
    /// </summary>
    public interface IDeviceOutputObserver
    {
        /// <summary>
        /// Called after the output value of a device channel changed (change-only: the same value is not reported twice in a row).
        /// The value is the requested value clamped to [-1, 1], not the value a device may have quantised it to.
        /// </summary>
        /// <remarks>
        /// Called on whatever thread applied the value (input thread, sequence timer, UI thread) while an internal per-device lock is held,
        /// which keeps the order of the values of a channel. The implementation must be fast, thread-safe, must not throw
        /// and must not call back into the play logic.
        /// An observer may be called once more shortly after its registration was disposed: the notification list is copied
        /// before the call, so a notification that is already in flight still reaches it. Implementations must tolerate this
        /// (e.g. ignore the call after they were stopped).
        /// </remarks>
        /// <param name="device">The device the value was applied to.</param>
        /// <param name="channel">The channel of the device.</param>
        /// <param name="value">The new output value.</param>
        void OnOutputChanged(Device device, int channel, float value);
    }
}
