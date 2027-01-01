using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Settings;
using System;
using System.Collections.Generic;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// MouldKing H4 (MKH4.0 module, e.g. from the 2D plotter set) with four motor ports (A, B, C, D).
/// All behaviour is implemented in <see cref="MKControlPlusBase"/>, this class only fixes the port count and
/// the device type.
/// </summary>
internal sealed class MKH4 : MKControlPlusBase
{
    /// <summary>
    /// Number of motor ports (A, B, C, D) of the MKH4.0 module.
    /// </summary>
    internal const int CHANNEL_COUNT = 4;

    /// <summary>
    /// Largest max servo angle in degrees: 1000 turns in both directions.
    /// With the XL motor (594000 units per turn) the largest target is 594,000,000 units plus the centre
    /// (at most 180 degrees), far below <see cref="int.MaxValue"/>. A single constant, so that the limit is easy to change.
    /// </summary>
    internal const int MAX_SERVO_ANGLE_LIMIT = 360000;

    /// <summary>
    /// Creates the device. This is the only constructor, so that Autofac and the tests use the same path.
    /// </summary>
    /// <param name="name">Display name of the device.</param>
    /// <param name="address">Bluetooth address.</param>
    /// <param name="settings">Stored device settings.</param>
    /// <param name="deviceRepository">Repository that persists the settings.</param>
    /// <param name="bleService">Platform BLE service.</param>
    /// <param name="time">Time source for all waiting, null (not registered in the container) means the system clock.</param>
    public MKH4(string name, string address, IEnumerable<NamedSetting> settings, IDeviceRepository deviceRepository, IBluetoothLEService bleService, TimeProvider? time = null)
        : base(name, address, settings, deviceRepository, bleService, CHANNEL_COUNT, time)
    {
    }

    /// <summary>
    /// Device type of this class.
    /// </summary>
    public override DeviceType DeviceType => DeviceType.MKH4;

    /// <summary>
    /// The MKH4.0 moves to absolute positions and may turn many times, the MKH6.0 (port F position rules) stays at the default.
    /// </summary>
    protected override int MaxServoAngleLimit => MAX_SERVO_ANGLE_LIMIT;
}
