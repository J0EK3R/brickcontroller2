using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Settings;
using System;
using System.Collections.Generic;

namespace BrickController2.DeviceManagement.MouldKing;

/// <summary>
/// MouldKing H6 (MKH6.0 hub, real device name e.g. YX-0227X6) with six motor ports (A to F).
/// All behaviour is implemented in <see cref="MKControlPlusBase"/>, this class only fixes the port count and
/// the device type.
/// </summary>
internal sealed class MKH6 : MKControlPlusBase
{
    /// <summary>
    /// Number of motor ports (A to F) of the MKH6.0 hub.
    /// </summary>
    internal const int CHANNEL_COUNT = 6;

    /// <summary>
    /// Creates the device. This is the only constructor, so that Autofac and the tests use the same path.
    /// </summary>
    /// <param name="name">Display name of the device.</param>
    /// <param name="address">Bluetooth address.</param>
    /// <param name="settings">Stored device settings.</param>
    /// <param name="deviceRepository">Repository that persists the settings.</param>
    /// <param name="bleService">Platform BLE service.</param>
    /// <param name="time">Time source for all waiting, null (not registered in the container) means the system clock.</param>
    public MKH6(string name, string address, IEnumerable<NamedSetting> settings, IDeviceRepository deviceRepository, IBluetoothLEService bleService, TimeProvider? time = null)
        : base(name, address, settings, deviceRepository, bleService, CHANNEL_COUNT, time)
    {
    }

    /// <summary>
    /// Device type of this class.
    /// </summary>
    public override DeviceType DeviceType => DeviceType.MKH6;

    /// <summary>
    /// The MKH6.0 firmware rules for position moves on port F apply (pre-telegram, no speed message during a move,
    /// 200 ms between position messages), see <see cref="MKControlPlusPositionRules"/>.
    /// </summary>
    protected override bool UsesPositionRules => true;
}
