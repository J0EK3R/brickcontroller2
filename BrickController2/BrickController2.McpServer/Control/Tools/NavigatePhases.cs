// Stopwatch of the phases of one navigate call (diagnosis of slow answers).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace BrickController2.McpServer.Control.Tools;

/// <summary>
/// Measures how long the steps of one <c>navigate</c> call take, so a slow answer can be traced to the server (first page read,
/// UI thread close / open, settle wait, watch window, usage probe) or, when their sum is small, to the network. Only measures:
/// it changes no behaviour and no timing of the call.
/// </summary>
public sealed class NavigatePhases(TimeProvider time)
{
    /// <summary>
    /// Phase names in the order of the answer; a phase that did not run is reported as 0.
    /// </summary>
    public static readonly string[] Names = ["readMs", "closeMs", "openMs", "settleMs", "watchMs", "probeMs"];

    private readonly Dictionary<string, long> _ms = [];

    /// <summary>
    /// Runs a step and adds its duration to the phase of the given name.
    /// </summary>
    /// <typeparam name="T">The result of the step.</typeparam>
    /// <param name="phase">One of <see cref="Names"/>.</param>
    /// <param name="step">The step.</param>
    public async Task<T> TimeAsync<T>(string phase, Func<Task<T>> step)
    {
        var started = time.GetTimestamp();
        try
        {
            return await step();
        }
        finally
        {
            _ms[phase] = _ms.GetValueOrDefault(phase) + (long)time.GetElapsedTime(started).TotalMilliseconds;
        }
    }

    /// <summary>
    /// The phases as the answer field <c>phasesMs</c> (all keys present).
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject();
        foreach (var name in Names)
        {
            json[name] = _ms.GetValueOrDefault(name);
        }

        return json;
    }

    /// <summary>
    /// The phases that ran, as one short text for the audit trace.
    /// </summary>
    public override string ToString() => string.Join(' ', _ms.Select(p => $"{p.Key}={p.Value}"));
}
