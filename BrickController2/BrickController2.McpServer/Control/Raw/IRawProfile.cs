// Description of how raw telegrams are checked, framed and stopped for one device family.
using System;
using System.Collections.Generic;

namespace BrickController2.McpServer.Control.Raw;

/// <summary>
/// A raw profile makes a device type raw-capable. Devices without a profile answer <c>raw_unsupported</c>. A new
/// device family is added by implementing this interface and listing it in <see cref="RawProfiles"/>.
/// </summary>
public interface IRawProfile
{
    /// <summary>
    /// <c>DeviceType.ToString()</c> of the devices this profile is for (the type itself may not exist in every channel).
    /// </summary>
    string DeviceTypeName { get; }

    /// <summary>
    /// Characteristic the device writes its messages to.
    /// </summary>
    Guid WriteCharacteristic { get; }

    /// <summary>
    /// Largest number of bytes of one BLE write.
    /// </summary>
    int PacketSize { get; }

    /// <summary>
    /// The telegram that stops all motors.
    /// </summary>
    byte[] StopTelegram { get; }

    /// <summary>
    /// Checks a payload and splits it into messages. Throws <see cref="RawPolicyException"/> when anything is not allowed.
    /// </summary>
    /// <param name="payload">The decoded bytes of one call.</param>
    IReadOnlyList<RawMessage> Validate(byte[] payload);

    /// <summary>
    /// Creates the reassembler for the messages the device writes itself.
    /// </summary>
    /// <param name="time">Clock for the stale detection.</param>
    TelegramFramer CreateFramer(TimeProvider time);
}

/// <summary>
/// All known raw profiles.
/// </summary>
public static class RawProfiles
{
    private static readonly IRawProfile[] All = [new TwProfile(), new TwProfile("MKH6", 6)];

    /// <summary>
    /// Finds the profile for a device type name.
    /// </summary>
    /// <param name="deviceTypeName"><c>DeviceType.ToString()</c>.</param>
    /// <returns>The profile or null.</returns>
    public static IRawProfile? Find(string deviceTypeName)
    {
        foreach (var profile in All)
        {
            if (string.Equals(profile.DeviceTypeName, deviceTypeName, StringComparison.Ordinal))
            {
                return profile;
            }
        }

        return null;
    }
}
