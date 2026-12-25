// One test run of a sequence on a device output.
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Tools;

namespace BrickController2.McpServer.Control.Sequences;

/// <summary>
/// A running (or just finished) test run. The points are a snapshot taken at the start, so later edits of the stored sequence
/// cannot change a running run (edits are refused while it runs anyway). Mutable state is only touched under the run's lock.
/// </summary>
public sealed class SequenceRun
{
    /// <summary>
    /// Creates a run.
    /// </summary>
    internal SequenceRun(int id, int sequenceId, string sequenceName, Device device, int channel, bool invert, bool servo, bool loop, bool interpolate,
        IReadOnlyList<(float Value, int DurationMs)> points, DateTimeOffset startedAt, int maxMs)
    {
        Id = id;
        SequenceId = sequenceId;
        SequenceName = sequenceName;
        Device = device;
        Channel = channel;
        Invert = invert;
        Servo = servo;
        Loop = loop;
        Interpolate = interpolate;
        Points = points;
        StartedAt = startedAt;
        MaxMs = maxMs;
    }

    /// <summary>
    /// Run number (counts up from 1 per server run).
    /// </summary>
    public int Id { get; }

    /// <summary>
    /// Id of the sequence.
    /// </summary>
    public int SequenceId { get; }

    /// <summary>
    /// Name of the sequence at the start.
    /// </summary>
    public string SequenceName { get; }

    /// <summary>
    /// The driven device.
    /// </summary>
    public Device Device { get; }

    /// <summary>
    /// The driven channel.
    /// </summary>
    public int Channel { get; }

    /// <summary>
    /// Whether the values are negated.
    /// </summary>
    public bool Invert { get; }

    /// <summary>
    /// Whether the channel is a servo (value = position, the end is the centre).
    /// </summary>
    public bool Servo { get; }

    /// <summary>
    /// Whether the sequence repeats.
    /// </summary>
    public bool Loop { get; }

    /// <summary>
    /// Whether the value glides between the points.
    /// </summary>
    public bool Interpolate { get; }

    /// <summary>
    /// The control points of the snapshot.
    /// </summary>
    public IReadOnlyList<(float Value, int DurationMs)> Points { get; }

    /// <summary>
    /// When the run started.
    /// </summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>
    /// Hard time limit in milliseconds.
    /// </summary>
    public int MaxMs { get; }

    /// <summary>
    /// When the run ends at the latest.
    /// </summary>
    public DateTimeOffset EndsAt => StartedAt.AddMilliseconds(MaxMs);

    /// <summary>
    /// Why the run ended (null while it runs): <c>completed</c>, <c>max_duration</c>, <c>stopped</c>, <c>interrupted</c>,
    /// <c>control_off</c>, <c>disconnected</c>, <c>link_lost</c> or <c>error</c>.
    /// </summary>
    public string? EndReason { get; internal set; }

    /// <summary>
    /// When the run ended.
    /// </summary>
    public DateTimeOffset? EndedAt { get; internal set; }

    /// <summary>
    /// The lease the run holds (null before the first write).
    /// </summary>
    internal RunLeaseToken? Token { get; set; }

    /// <summary>
    /// Whether the run has ended.
    /// </summary>
    public bool Ended => EndReason is not null;

    /// <summary>
    /// The run as JSON.
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["id"] = Id,
            ["sequence"] = SequenceName,
            ["deviceId"] = Device.Id,
            ["channel"] = Channel,
            ["invert"] = Invert,
            ["kind"] = Servo ? "servo" : "motor",
            ["startedAt"] = ToolJson.Timestamp(StartedAt),
            ["endsAt"] = ToolJson.Timestamp(EndsAt),
            ["maxMs"] = MaxMs,
        };
        if (EndReason is not null)
        {
            json["endReason"] = EndReason;
            json["endedAt"] = ToolJson.Timestamp(EndedAt!.Value);
        }

        return json;
    }
}
