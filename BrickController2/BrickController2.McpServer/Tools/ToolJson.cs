// Shared JSON conversion helpers of the tools.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Diagnostics;
using BrickController2.Settings;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Conversion of devices, buffers and timestamps to JSON.
/// </summary>
public static class ToolJson
{
    /// <summary>
    /// Largest size (characters) of the entry list of one tool answer.
    /// </summary>
    public const int MaxResponseChars = 100_000;

    /// <summary>
    /// ISO-8601 UTC timestamp with milliseconds.
    /// </summary>
    /// <param name="timestamp">The time to format.</param>
    public static string Timestamp(DateTimeOffset timestamp) => timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    /// <summary>
    /// Upper case hex without separators.
    /// </summary>
    /// <param name="data">The bytes.</param>
    public static string Hex(byte[] data) => Convert.ToHexString(data);

    /// <summary>
    /// Takes a stable snapshot of the device list (the collection is changed on the UI thread while tools run on another).
    /// </summary>
    /// <param name="devices">The live collection.</param>
    public static IReadOnlyList<Device> Snapshot(ObservableCollection<Device> devices)
    {
        // Enumerating while the UI thread modifies the collection can throw; a retry nearly always succeeds.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return devices.ToArray();
            }
            catch (InvalidOperationException) when (attempt < 4)
            {
                // try again
            }
        }
    }

    /// <summary>
    /// Describes a device (without settings and traffic).
    /// </summary>
    /// <param name="device">The device.</param>
    public static JsonObject Describe(Device device) => new()
    {
        ["id"] = device.Id,
        ["name"] = device.Name,
        ["type"] = device.DeviceType.ToString(),
        ["address"] = device.Address,
        ["state"] = device.DeviceState.ToString(),
        ["firmware"] = device.FirmwareVersion,
        ["hardware"] = device.HardwareVersion,
        ["battery"] = device.BatteryVoltage,
        ["batterySign"] = device.BatteryVoltageSign,
        ["channels"] = device.NumberOfChannels,
        ["outputLevel"] = device.OutputLevel,
        ["outputLevels"] = device.NumberOfOutputLevels,
        ["supportsMacros"] = device.SupportsMacros,
        ["hasSettings"] = device.HasSettings,
    };

    /// <summary>
    /// Describes one device setting.
    /// </summary>
    /// <param name="setting">The setting.</param>
    public static JsonObject Describe(NamedSetting setting) => new()
    {
        ["name"] = setting.Name,
        ["value"] = Value(setting.Value),
        ["default"] = Value(setting.DefaultValue),
        ["group"] = setting.Group,
    };

    /// <summary>
    /// Converts a setting value to JSON without reflection (unknown types become their text form).
    /// </summary>
    /// <param name="value">The value.</param>
    public static JsonNode? Value(object? value) => value switch
    {
        null => null,
        bool b => b,
        int i => i,
        long l => l,
        float f => f,
        double d => d,
        string s => s,
        _ => value.ToString(),
    };

    /// <summary>
    /// Describes a trace entry.
    /// </summary>
    /// <param name="entry">The entry.</param>
    public static JsonObject Describe(RingEntry<TraceEntry> entry) => new()
    {
        ["seq"] = entry.Seq,
        ["ts"] = Timestamp(entry.Item.Timestamp),
        ["level"] = LevelName(entry.Item.Level),
        ["source"] = entry.Item.Source,
        ["message"] = entry.Item.Message,
    };

    /// <summary>
    /// Describes a BLE traffic entry.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="deviceIds">Map from device address to device id.</param>
    public static JsonObject Describe(RingEntry<BleTrafficEntry> entry, IReadOnlyDictionary<string, string> deviceIds)
    {
        var item = entry.Item;
        var json = new JsonObject
        {
            ["seq"] = entry.Seq,
            ["ts"] = Timestamp(item.Timestamp),
            ["deviceId"] = item.Address is not null && deviceIds.TryGetValue(item.Address, out var id) ? id : null,
            ["address"] = item.Address,
            ["direction"] = BleKinds.Name(item.Direction),
            ["kind"] = BleKinds.Name(item.Kind),
            ["characteristic"] = item.Characteristic?.ToString(),
            ["manufacturerId"] = item.ManufacturerId,
            ["length"] = item.Length,
            ["hex"] = Hex(item.Data),
            ["truncated"] = item.Length > item.Data.Length,
            ["ok"] = item.Ok,
            ["error"] = item.Error,
        };
        if (item.Detail is not null)
        {
            json["detail"] = item.Detail;
        }

        return json;
    }

    /// <summary>
    /// Short name of a log level (debug, info, warn, error, critical).
    /// </summary>
    /// <param name="level">The level.</param>
    public static string LevelName(Microsoft.Extensions.Logging.LogLevel level) => level switch
    {
        Microsoft.Extensions.Logging.LogLevel.Trace or Microsoft.Extensions.Logging.LogLevel.Debug => "debug",
        Microsoft.Extensions.Logging.LogLevel.Information => "info",
        Microsoft.Extensions.Logging.LogLevel.Warning => "warn",
        Microsoft.Extensions.Logging.LogLevel.Error => "error",
        _ => "critical",
    };

    /// <summary>
    /// Builds the common cursor answer <c>{entries, nextCursor, oldestSeq, dropped}</c>, cutting the entry list when the
    /// answer would exceed <see cref="MaxResponseChars"/> (the cursor then points right behind the last returned entry).
    /// </summary>
    /// <typeparam name="T">Buffer item type.</typeparam>
    /// <param name="result">The ring buffer read result.</param>
    /// <param name="describe">Converts one entry to JSON.</param>
    public static JsonObject Page<T>(RingReadResult<T> result, Func<RingEntry<T>, JsonObject> describe)
    {
        var entries = new JsonArray();
        var size = 0;
        var nextCursor = result.NextCursor;
        foreach (var entry in result.Entries)
        {
            var json = describe(entry);
            size += json.ToJsonString().Length;
            if (size > MaxResponseChars && entries.Count > 0)
            {
                nextCursor = entry.Seq;
                break;
            }

            entries.Add(json);
        }

        return new JsonObject
        {
            ["entries"] = entries,
            ["nextCursor"] = nextCursor,
            ["oldestSeq"] = result.OldestSeq,
            ["dropped"] = result.Dropped,
        };
    }

    /// <summary>
    /// Describes the fill state of a ring buffer.
    /// </summary>
    /// <typeparam name="T">Buffer item type.</typeparam>
    /// <param name="buffer">The buffer.</param>
    public static JsonObject Describe<T>(RingBuffer<T> buffer) => new()
    {
        ["capacity"] = buffer.Capacity,
        ["count"] = buffer.Count,
        ["oldestSeq"] = buffer.OldestSeq,
        ["nextSeq"] = buffer.NextSeq,
    };
}
