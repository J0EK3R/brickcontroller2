// MgmtProtocol: pure encoders/decoders of the Linux Bluetooth management API (the kernel's control channel).
using System;
using System.Collections.Generic;
using System.Buffers.Binary;

namespace BrickController2.Linux.Bluetooth;

/// <summary>
/// Result of a management command.
/// </summary>
/// <param name="Opcode">Command the reply belongs to.</param>
/// <param name="Status">0 = success, otherwise a MGMT_STATUS_* code.</param>
/// <param name="Parameters">Return parameters of the command (empty for command status).</param>
public sealed record MgmtReply(ushort Opcode, byte Status, byte[] Parameters);

/// <summary>
/// Controller capabilities for advertising as reported by <c>Read Advertising Features</c>.
/// </summary>
/// <param name="SupportedFlags">MGMT_ADV_FLAG_* bits the kernel accepts.</param>
/// <param name="MaxAdvDataLength">Maximum advertising data bytes.</param>
/// <param name="MaxInstances">Number of advertising instances (highest valid instance number).</param>
/// <param name="ActiveInstances">Numbers of the instances that are active in the kernel right now (all owners).</param>
public sealed record MgmtAdvertisingFeatures(uint SupportedFlags, byte MaxAdvDataLength, byte MaxInstances, IReadOnlyList<byte>? ActiveInstances = null)
{
    /// <summary>
    /// True when per-instance advertising intervals can be set (Add Extended Advertising Parameters).
    /// </summary>
    public bool SupportsIntervals => (SupportedFlags & MgmtProtocol.FlagParamIntervals) != 0;
}

/// <summary>
/// Byte level helpers for the management protocol. Format of a packet: opcode/event code (u16), controller index (u16),
/// parameter length (u16), parameters; all little endian.
/// </summary>
public static class MgmtProtocol
{
    /// <summary>
    /// Controller index meaning "no controller" (version / index list commands).
    /// </summary>
    public const ushort NoController = 0xFFFF;

    /// <summary>
    /// Opcode: Read Management Version Information.
    /// </summary>
    public const ushort OpReadVersion = 0x0001;

    /// <summary>
    /// Opcode: Read Advertising Features.
    /// </summary>
    public const ushort OpReadAdvertisingFeatures = 0x003D;

    /// <summary>
    /// Opcode: Add Advertising.
    /// </summary>
    public const ushort OpAddAdvertising = 0x003E;

    /// <summary>
    /// Opcode: Remove Advertising.
    /// </summary>
    public const ushort OpRemoveAdvertising = 0x003F;

    /// <summary>
    /// Opcode: Add Extended Advertising Parameters.
    /// </summary>
    public const ushort OpAddExtAdvParams = 0x0054;

    /// <summary>
    /// Opcode: Add Extended Advertising Data.
    /// </summary>
    public const ushort OpAddExtAdvData = 0x0055;

    /// <summary>
    /// Event code: Command Complete.
    /// </summary>
    public const ushort EventCommandComplete = 0x0001;

    /// <summary>
    /// Event code: Command Status.
    /// </summary>
    public const ushort EventCommandStatus = 0x0002;

    /// <summary>
    /// Event code: Discovering (a scan was started or stopped on a controller; parameters: address type, discovering).
    /// </summary>
    public const ushort EventDiscovering = 0x0013;

    /// <summary>
    /// Advertising flag <c>MGMT_ADV_FLAG_CONNECTABLE</c> (bit 0): the instance is advertised as connectable (ADV_IND). The kernel then
    /// advertises with the public address and does not have to program a new random address, which a controller refuses while it scans.
    /// It adds no Flags AD field (only the discoverable / managed flags do), so the data stays at the same PDU position.
    /// </summary>
    public const uint FlagConnectable = 1u << 0;

    /// <summary>
    /// Advertising flag: include the TX power AD.
    /// </summary>
    public const uint FlagTxPower = 1u << 4;

    /// <summary>
    /// Advertising flag (Add Extended Advertising Parameters): min/max interval fields are valid.
    /// </summary>
    public const uint FlagParamIntervals = 1u << 14;

    /// <summary>
    /// <c>MGMT_ADV_PARAM_TIMEOUT</c> (bit 13, include/net/bluetooth/mgmt.h): the timeout field of the parameters is valid.
    /// </summary>
    public const uint FlagParamTimeout = 1u << 13;

    /// <summary>
    /// Advertising flag: use the TX power field of the parameters.
    /// </summary>
    public const uint FlagParamTxPower = 1u << 15;

    /// <summary>
    /// Wraps parameters into a command packet.
    /// </summary>
    public static byte[] Command(ushort opcode, ushort controller, ReadOnlySpan<byte> parameters)
    {
        var packet = new byte[6 + parameters.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, opcode);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), controller);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)parameters.Length);
        parameters.CopyTo(packet.AsSpan(6));
        return packet;
    }

    /// <summary>
    /// <c>Add Advertising</c>: instance, flags, duration, timeout, advertising data (no scan response).
    /// Re-sending the same instance replaces its data.
    /// </summary>
    /// <param name="controller">Controller index (0 for hci0).</param>
    /// <param name="instance">Instance number.</param>
    /// <param name="flags">MGMT_ADV_FLAG_* bits.</param>
    /// <param name="adData">Complete advertising data.</param>
    public static byte[] AddAdvertising(ushort controller, byte instance, uint flags, ReadOnlySpan<byte> adData, ushort timeoutSeconds = 0)
    {
        var parameters = new byte[11 + adData.Length];
        parameters[0] = instance;
        BinaryPrimitives.WriteUInt32LittleEndian(parameters.AsSpan(1), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(parameters.AsSpan(5), 0); // duration 0: no per-instance rotation limit
        BinaryPrimitives.WriteUInt16LittleEndian(parameters.AsSpan(7), timeoutSeconds); // timeout in seconds, 0: advertise until removed
        parameters[9] = (byte)adData.Length;
        parameters[10] = 0; // scan response length
        adData.CopyTo(parameters.AsSpan(11));
        return Command(OpAddAdvertising, controller, parameters);
    }

    /// <summary>
    /// <c>Remove Advertising</c> (instance 0 removes all).
    /// </summary>
    public static byte[] RemoveAdvertising(ushort controller, byte instance) => Command(OpRemoveAdvertising, controller, [instance]);

    /// <summary>
    /// <c>Add Extended Advertising Parameters</c>: instance, flags, duration, timeout, min/max interval (units of 0.625 ms),
    /// TX power (dBm, 127 = no preference).
    /// </summary>
    public static byte[] AddExtendedAdvertisingParameters(ushort controller, byte instance, uint flags, uint minIntervalUnits, uint maxIntervalUnits, sbyte txPower, ushort timeoutSeconds = 0)
    {
        var parameters = new byte[18];
        parameters[0] = instance;
        // the timeout field only counts when its flag bit is set (kernel: add_ext_adv_params)
        BinaryPrimitives.WriteUInt32LittleEndian(parameters.AsSpan(1), timeoutSeconds > 0 ? flags | FlagParamTimeout : flags);
        BinaryPrimitives.WriteUInt16LittleEndian(parameters.AsSpan(5), 0); // duration: kernel default (flag bit 12 not set)
        BinaryPrimitives.WriteUInt16LittleEndian(parameters.AsSpan(7), timeoutSeconds);
        BinaryPrimitives.WriteUInt32LittleEndian(parameters.AsSpan(9), minIntervalUnits);
        BinaryPrimitives.WriteUInt32LittleEndian(parameters.AsSpan(13), maxIntervalUnits);
        parameters[17] = (byte)txPower;
        return Command(OpAddExtAdvParams, controller, parameters);
    }

    /// <summary>
    /// <c>Add Extended Advertising Data</c>: replaces the advertising data of an instance that exists.
    /// </summary>
    public static byte[] AddExtendedAdvertisingData(ushort controller, byte instance, ReadOnlySpan<byte> adData)
    {
        var parameters = new byte[3 + adData.Length];
        parameters[0] = instance;
        parameters[1] = (byte)adData.Length;
        parameters[2] = 0; // scan response length
        adData.CopyTo(parameters.AsSpan(3));
        return Command(OpAddExtAdvData, controller, parameters);
    }

    /// <summary>
    /// Converts a millisecond interval into controller units of 0.625 ms (at least 0x20 = 20 ms, the BLE minimum for connectable data).
    /// </summary>
    public static uint IntervalUnits(int milliseconds) => (uint)Math.Max(0x20, milliseconds * 1000 / 625);

    /// <summary>
    /// Parses one received packet; returns null for events that are not a command reply.
    /// </summary>
    public static MgmtReply? ParseReply(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 6)
        {
            return null;
        }

        var eventCode = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
        if (packet.Length < 6 + length || length < 3)
        {
            return null;
        }

        var body = packet.Slice(6, length);
        if (eventCode is not (EventCommandComplete or EventCommandStatus))
        {
            return null;
        }

        var opcode = BinaryPrimitives.ReadUInt16LittleEndian(body);
        return new MgmtReply(opcode, body[2], eventCode == EventCommandComplete ? body[3..].ToArray() : []);
    }

    /// <summary>
    /// Parses a Discovering event.
    /// </summary>
    /// <returns>The controller index and whether a scan is running now; null for every other packet.</returns>
    public static (ushort Controller, bool Discovering)? ParseDiscovering(ReadOnlySpan<byte> packet)
    {
        // header (6) + address type (1) + discovering (1)
        if (packet.Length < 8 || BinaryPrimitives.ReadUInt16LittleEndian(packet) != EventDiscovering
            || BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]) < 2)
        {
            return null;
        }

        return (BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]), packet[7] != 0);
    }

    /// <summary>
    /// Decodes the return parameters of <c>Read Advertising Features</c>.
    /// </summary>
    /// <returns>The features, or null when the parameters are too short.</returns>
    public static MgmtAdvertisingFeatures? ParseAdvertisingFeatures(ReadOnlySpan<byte> parameters)
    {
        if (parameters.Length < 8)
        {
            return null;
        }

        // layout: flags(4) max_adv_data_len max_scan_rsp_len max_instances num_instances instance[num_instances]
        var count = Math.Min((int)parameters[7], parameters.Length - 8);
        return new MgmtAdvertisingFeatures(BinaryPrimitives.ReadUInt32LittleEndian(parameters), parameters[4], parameters[6], parameters.Slice(8, count).ToArray());
    }

    /// <summary>
    /// Human readable text of a MGMT_STATUS_* code.
    /// </summary>
    public static string StatusText(byte status) => status switch
    {
        0x00 => "success",
        0x01 => "unknown command",
        0x02 => "not connected",
        0x03 => "failed",
        0x04 => "connect failed",
        0x05 => "authentication failed",
        0x06 => "not paired",
        0x07 => "no resources",
        0x08 => "timeout",
        0x09 => "already connected",
        0x0A => "busy",
        0x0B => "rejected",
        0x0C => "not supported",
        0x0D => "invalid parameters",
        0x0E => "disconnected",
        0x0F => "not powered",
        0x10 => "cancelled",
        0x11 => "invalid index",
        0x12 => "rfkilled",
        _ => $"status 0x{status:X2}",
    };
}
